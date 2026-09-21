using System.Data;
using System.Data.Common;
using System.Text.Json;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Jobs;

/// <summary>
/// SQL Server-backed durable job queue. All lease and admission decisions use the database clock and
/// are protected by SQL locks so multiple API instances can safely share the same tables.
/// </summary>
public sealed class SqlServerAgentJobStore : IAgentJobStore
{
    private const int QueuedStatus = (int)AgentJobStatus.Queued;
    private const int RunningStatus = (int)AgentJobStatus.Running;
    private const int AwaitingApprovalStatus = (int)AgentJobStatus.AwaitingApproval;
    private const int ApprovalIntegratingStatus = (int)AgentJobStatus.ApprovalIntegrating;
    private const int RejectingStatus = (int)AgentJobStatus.Rejecting;
    private const int SucceededStatus = (int)AgentJobStatus.Succeeded;
    private const int FailedStatus = (int)AgentJobStatus.Failed;
    private const int CancelledStatus = (int)AgentJobStatus.Cancelled;
    private const int MaximumLeaseOwnerLength = 200;
    private const int FencingTokenExhaustedErrorNumber = 51282;

    // Restore admission is intentionally separate from the persisted writer format.
    private static readonly JsonSerializerOptions RestoreJsonOptions = new(FileAgentJobStore.CreateJsonOptions())
    {
        AllowDuplicateProperties = false
    };

    private static readonly ColumnSpecification[] RequiredColumns =
    [
        new("AgentJobs", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentJobs", "TenantIdSha256", "char", 64, 0, false, "Latin1_General_100_BIN2"),
        new("AgentJobs", "PrincipalIdSha256", "char", 64, 0, false, "Latin1_General_100_BIN2"),
        new("AgentJobs", "Status", "tinyint", 1, 0, false),
        new("AgentJobs", "Payload", "nvarchar", -1, 0, false),
        new("AgentJobs", "CreatedAt", "datetimeoffset", 10, 7, false),
        new("AgentJobs", "UpdatedAt", "datetimeoffset", 10, 7, false),
        new("AgentJobs", "CancellationRequested", "bit", 1, 0, false),
        new("AgentJobs", "NextAttemptAt", "datetimeoffset", 10, 7, true),
        new("AgentJobs", "LeaseOwner", "nvarchar", MaximumLeaseOwnerLength * 2, 0, true),
        new("AgentJobs", "LeaseExpiresAt", "datetimeoffset", 10, 7, true),
        new("AgentJobs", "FencingToken", "bigint", 8, 0, false),
        new("AgentJobs", "ParentJobId", "uniqueidentifier", 16, 0, true),
        new("AgentJobs", "IdempotencyKeyHash", "char", 64, 0, true),
        new("AgentJobs", "IdempotencyRequestHash", "char", 64, 0, true),
        new("AgentJobs", "DecisionIdempotencyKeyHash", "char", 64, 0, true, "Latin1_General_100_BIN2"),
        new("AgentJobs", "DecisionIdempotencyRequestHash", "char", 64, 0, true, "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "DecisionIdempotencyKeyHash", "char", 64, 0, false,
            "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentJobDecisionIdempotencyLedger", "TenantIdSha256", "char", 64, 0, false,
            "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "PrincipalIdSha256", "char", 64, 0, false,
            "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "DecisionIdempotencyRequestHash", "char", 64, 0, false,
            "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "RetryGeneration", "int", 4, 0, false),
        new("AgentJobDecisionIdempotencyLedger", "DecisionOperationId", "uniqueidentifier", 16, 0, true),
        new("AgentJobDecisionIdempotencyLedger", "CreatedAt", "datetimeoffset", 10, 7, false),
        new("AgentJobs", "DeploymentRouteSchemaVersion", "smallint", 2, 0, true),
        new(
            "AgentJobs",
            "DeploymentRouteSha256",
            "char",
            64,
            0,
            true,
            "Latin1_General_100_BIN2"),
        new("AgentJobEvents", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentJobEvents", "Sequence", "bigint", 8, 0, false),
        new("AgentJobEvents", "Payload", "nvarchar", -1, 0, false),
        new("AgentJobEvents", "CreatedAt", "datetimeoffset", 10, 7, false),
        new("AgentSubmissionAdmissionControl", "ControlId", "tinyint", 1, 0, false),
        new("AgentSubmissionAdmissionControl", "Mode", "tinyint", 1, 0, false),
        new("AgentSubmissionAdmissionControl", "Version", "bigint", 8, 0, false),
        new("AgentSubmissionAdmissionControl", "UpdatedAt", "datetimeoffset", 10, 7, false)
    ];

    private static readonly string[] RequiredDatabaseObjects =
    [
        "INDEX:AgentJobs:PK_AgentJobs",
        "INDEX:AgentJobs:IX_AgentJobs_Admission",
        "INDEX:AgentJobs:IX_AgentJobs_Claim",
        "INDEX:AgentJobs:IX_AgentJobs_DecisionClaim",
        "INDEX:AgentJobs:IX_AgentJobs_UpdatedAt",
        "INDEX:AgentJobs:UX_AgentJobs_IdempotencyKeyHash",
        "INDEX:AgentJobs:UX_AgentJobs_DecisionIdempotencyKeyHash",
        "INDEX:AgentJobs:UX_AgentJobs_ParentJobId",
        "INDEX:AgentJobs:UX_AgentJobs_OwnerJobId",
        "FOREIGN_KEY:AgentJobs:FK_AgentJobs_ParentJob",
        "FOREIGN_KEY:AgentJobs:FK_AgentJobs_ParentJobOwner",
        "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_ResourceOwner",
        "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_RetryLineage",
        "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_IdempotencyPair",
        "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_DecisionIdempotencyPair",
        "INDEX:AgentJobDecisionIdempotencyLedger:PK_AgentJobDecisionIdempotencyLedger",
        "INDEX:AgentJobDecisionIdempotencyLedger:UX_AgentJobDecisionIdempotencyLedger_JobGeneration",
        "INDEX:AgentJobDecisionIdempotencyLedger:UX_AgentJobDecisionIdempotencyLedger_JobOperation",
        "FOREIGN_KEY:AgentJobDecisionIdempotencyLedger:FK_AgentJobDecisionIdempotencyLedger_AgentJobs",
        "CHECK_CONSTRAINT:AgentJobDecisionIdempotencyLedger:CK_AgentJobDecisionIdempotencyLedger_Identity",
        "CHECK_CONSTRAINT:AgentJobDecisionIdempotencyLedger:CK_AgentJobDecisionIdempotencyLedger_Operation",
        "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_DeploymentRouteIdentity",
        "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_NextAttemptAt",
        "INDEX:AgentJobEvents:PK_AgentJobEvents",
        "FOREIGN_KEY:AgentJobEvents:FK_AgentJobEvents_AgentJobs",
        "INDEX:AgentSubmissionAdmissionControl:PK_AgentSubmissionAdmissionControl",
        "CHECK_CONSTRAINT:AgentSubmissionAdmissionControl:CK_AgentSubmissionAdmissionControl_ControlId",
        "CHECK_CONSTRAINT:AgentSubmissionAdmissionControl:CK_AgentSubmissionAdmissionControl_Mode",
        "CHECK_CONSTRAINT:AgentSubmissionAdmissionControl:CK_AgentSubmissionAdmissionControl_Version"
    ];

    private readonly string _connectionString;
    private readonly bool _importLegacyJsonOnEmpty;
    private readonly AgentResourceOwner? _legacyJsonImportOwner;
    private readonly int _maxEventsPerJob;
    private readonly int _maxJobPayloadUtf8Bytes;
    private readonly int _maxEventPayloadUtf8Bytes;
    private readonly int _maxReadPayloadUtf8Bytes;
    private readonly SqlAgentJobReadAdmissionGate _payloadReadAdmission;
    private readonly AgentDeploymentRouteIdentity? _deploymentRoute;
    private readonly bool _readOnly;
    private readonly FileAgentJobStore _legacyStore;
    private readonly ILogger<SqlServerAgentJobStore> _logger;
    private readonly JsonSerializerOptions _jsonOptions = FileAgentJobStore.CreateJsonOptions();

    internal sealed record AgentJobLeaseClaimResponse(
        Guid JobId,
        AgentResourceOwner Owner,
        AgentJobStatus Status,
        string Payload,
        string LeaseOwner,
        long PreviousFencingToken,
        long FencingToken,
        DateTimeOffset LeaseIssuedAt,
        DateTimeOffset LeaseExpiresAt,
        bool CancellationRequested,
        Guid? ParentJobId,
        AgentJobDecisionIdempotency? DecisionIdempotency);

    internal sealed record AgentJobLeaseRenewalResponse(
        Guid JobId,
        AgentJobStatus Status,
        string LeaseOwner,
        long FencingToken,
        DateTimeOffset LeaseRenewedAt,
        DateTimeOffset LeaseExpiresAt,
        bool CancellationRequested);

    internal sealed record AgentJobLeaseSaveResponse(
        Guid JobId,
        AgentJobStatus Status,
        string? LeaseOwner,
        long FencingToken,
        bool CancellationRequested,
        bool Saved);

    public SqlServerAgentJobStore(
        IConfiguration configuration,
        FileAgentJobStore legacyStore,
        ILogger<SqlServerAgentJobStore> logger,
        AgentDeploymentRouteIdentity deploymentRoute,
        AgentJobOptions? options = null)
        : this(configuration, legacyStore, logger, deploymentRoute, options, readOnly: false)
    {
    }

    /// <summary>
    /// Creates a route-agnostic reader for operational export and benchmark tools. Mutating and
    /// lease-claiming methods fail closed; this factory cannot import legacy JSON snapshots.
    /// </summary>
    public static SqlServerAgentJobStore CreateReadOnly(
        IConfiguration configuration,
        FileAgentJobStore legacyStore,
        ILogger<SqlServerAgentJobStore> logger,
        AgentJobOptions? options = null) =>
        new(configuration, legacyStore, logger, deploymentRoute: null, options, readOnly: true);

    private SqlServerAgentJobStore(
        IConfiguration configuration,
        FileAgentJobStore legacyStore,
        ILogger<SqlServerAgentJobStore> logger,
        AgentDeploymentRouteIdentity? deploymentRoute,
        AgentJobOptions? options,
        bool readOnly)
    {
        _connectionString = configuration.GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException(
                "AgentJobs:Provider=SqlServer 时必须配置 ConnectionStrings:CodingAgent。");
        _importLegacyJsonOnEmpty = configuration.GetValue("AgentJobs:ImportLegacyJsonOnEmpty", true);
        _legacyJsonImportOwner = ReadOptionalOwner(
            configuration["AgentJobs:LegacyJsonImportOwner:TenantIdSha256"],
            configuration["AgentJobs:LegacyJsonImportOwner:PrincipalIdSha256"],
            "AgentJobs:LegacyJsonImportOwner");
        var selectedOptions = options ?? configuration.GetSection(AgentJobOptions.SectionName).Get<AgentJobOptions>()
            ?? new AgentJobOptions();
        // Capture values once; subsequent mutation of bound options cannot change active admission.
        _maxEventsPerJob = selectedOptions.MaxEventsPerJob;
        _maxJobPayloadUtf8Bytes = selectedOptions.MaxJobPayloadUtf8Bytes;
        _maxEventPayloadUtf8Bytes = selectedOptions.MaxEventPayloadUtf8Bytes;
        _maxReadPayloadUtf8Bytes = selectedOptions.MaxReadPayloadUtf8Bytes;
        if (_maxJobPayloadUtf8Bytes <= 0 || _maxJobPayloadUtf8Bytes > AgentJobOptions.MaximumConfiguredJobPayloadUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxJobPayloadUtf8Bytes is outside the SQL payload safety envelope.");
        if (_maxEventPayloadUtf8Bytes <= 0 || _maxEventPayloadUtf8Bytes > AgentJobOptions.MaximumConfiguredEventPayloadUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxEventPayloadUtf8Bytes is outside the SQL payload safety envelope.");
        if (_maxReadPayloadUtf8Bytes <= 0 || _maxReadPayloadUtf8Bytes > AgentJobOptions.MaximumConfiguredReadPayloadUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxReadPayloadUtf8Bytes is outside the SQL read safety envelope.");
        if (selectedOptions.MaxConcurrentSqlPayloadReads <= 0 ||
            selectedOptions.MaxConcurrentSqlPayloadReads > AgentJobOptions.MaximumConfiguredConcurrentSqlPayloadReads)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentSqlPayloadReads is outside the SQL read safety envelope.");
        _payloadReadAdmission = new SqlAgentJobReadAdmissionGate(selectedOptions.MaxConcurrentSqlPayloadReads);
        if (_maxEventsPerJob <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxEventsPerJob must be positive.");
        if (readOnly && _importLegacyJsonOnEmpty)
            throw new InvalidOperationException(
                "A read-only SQL agent job store requires AgentJobs:ImportLegacyJsonOnEmpty=false.");
        if (!readOnly && !AgentDeploymentRouteIdentityProtocol.IsValid(deploymentRoute))
            throw new ArgumentException(
                "Deployment route identity must use the current schema and a canonical lowercase SHA-256 digest.",
                nameof(deploymentRoute));
        _deploymentRoute = deploymentRoute;
        _readOnly = readOnly;
        _legacyStore = legacyStore;
        _logger = logger;
    }

    public bool SupportsDistributedLeases => true;
    public bool SupportsDurableCancellationIdempotency => true;
    public bool SupportsDurableDecisionIdempotency => true;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ValidateSchemaAsync(connection, cancellationToken);

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = "SELECT COUNT_BIG(*) FROM agent.AgentJobs;";
        var count = Convert.ToInt64(await countCommand.ExecuteScalarAsync(cancellationToken));
        if (count != 0 || !_importLegacyJsonOnEmpty) return;

        await _legacyStore.InitializeAsync(cancellationToken);
        var legacySnapshots = await _legacyStore.LoadAsync(cancellationToken);
        if (legacySnapshots.Count > 0 && _legacyJsonImportOwner is null)
        {
            throw new InvalidOperationException(
                "Legacy JSON job import is blocked because no explicit resource owner was configured. " +
                "Set AgentJobs:LegacyJsonImportOwner:TenantIdSha256 and PrincipalIdSha256 to canonical " +
                "lowercase SHA-256 digests, or disable AgentJobs:ImportLegacyJsonOnEmpty.");
        }

        var ownedLegacySnapshots = legacySnapshots
            .Select(snapshot => BindLegacySnapshotOwner(snapshot, _legacyJsonImportOwner!))
            .ToArray();
        var importedCount = await SaveLegacySnapshotsAsync(ownedLegacySnapshots, cancellationToken);

        if (importedCount > 0)
            _logger.LogInformation(
                "Imported {Count} legacy JSON agent job snapshots into SQL Server atomically; source files were retained.",
                importedCount);
    }

    public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
        LoadSnapshotsAsync(startupOnly: false, cancellationToken);

    public Task<IReadOnlyList<AgentJobSnapshot>> LoadStartupAsync(CancellationToken cancellationToken) =>
        LoadSnapshotsAsync(startupOnly: true, cancellationToken);

    private async Task<IReadOnlyList<AgentJobSnapshot>> LoadSnapshotsAsync(
        bool startupOnly,
        CancellationToken cancellationToken)
    {
        using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var jobs = new Dictionary<Guid, AgentJobSnapshot>();
        var budget = new SqlAgentJobPayloadReadBudget(_maxReadPayloadUtf8Bytes);

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = startupOnly
                ? """
                    SELECT JobId, TenantIdSha256, PrincipalIdSha256, Status, Payload,
                           CancellationRequested, NextAttemptAt, ParentJobId,
                           IdempotencyKeyHash, IdempotencyRequestHash,
                           DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash
                    FROM agent.AgentJobs
                    WHERE Status NOT IN (@SucceededStatus, @FailedStatus, @CancelledStatus)
                    ORDER BY CreatedAt, JobId;
                    """
                : """
                    SELECT JobId, TenantIdSha256, PrincipalIdSha256, Status, Payload,
                           CancellationRequested, NextAttemptAt, ParentJobId,
                           IdempotencyKeyHash, IdempotencyRequestHash,
                           DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash
                    FROM agent.AgentJobs
                    ORDER BY CreatedAt, JobId;
                    """;
            if (startupOnly)
                AddTerminalStatusParameters(command);

            await using var reader = await ExecutePayloadReaderAsync(command, cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var jobId = reader.GetGuid(0);
                var owner = ReadOwner(reader, 1, 2, jobId);
                var job = DeserializeJob(
                    jobId,
                    owner,
                    reader.GetByte(3),
                    await ReadPayloadAsync(reader, 4, jobId, sequence: null, cancellationToken, budget),
                    reader.GetBoolean(5),
                    reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                    reader.IsDBNull(7) ? null : reader.GetGuid(7));
                jobs.Add(jobId, new AgentJobSnapshot(job, [])
                {
                    Idempotency = ReadIdempotency(reader, 8, 9),
                    DecisionIdempotency = ReadDecisionIdempotency(reader, 10, 11),
                    Owner = owner
                });
            }
        }

        if (jobs.Count == 0)
            return [];

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = startupOnly
                ? """
                    SELECT retained.JobId, retained.Sequence, retained.Payload
                    FROM agent.AgentJobs AS job
                    CROSS APPLY
                    (
                        SELECT TOP (@MaxEventsPerJob)
                            event.JobId, event.Sequence, event.Payload
                        FROM agent.AgentJobEvents AS event
                        WHERE event.JobId = job.JobId
                        ORDER BY event.Sequence DESC
                    ) AS retained
                    WHERE job.Status NOT IN (@SucceededStatus, @FailedStatus, @CancelledStatus)
                    ORDER BY retained.JobId, retained.Sequence;
                    """
                : """
                    SELECT JobId, Sequence, Payload
                    FROM agent.AgentJobEvents
                    ORDER BY JobId, Sequence;
                    """;
            if (startupOnly)
            {
                command.Parameters.Add(new SqlParameter("@MaxEventsPerJob", SqlDbType.Int)
                {
                    Value = _maxEventsPerJob
                });
                AddTerminalStatusParameters(command);
            }

            await using var reader = await ExecutePayloadReaderAsync(command, cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var jobId = reader.GetGuid(0);
                if (!jobs.TryGetValue(jobId, out var snapshot))
                    throw new InvalidOperationException($"SQL job event {jobId}/{reader.GetInt64(1)} has no parent job.");
                var sequence = reader.GetInt64(1);
                snapshot.Events.Add(DeserializeEvent(jobId, sequence,
                    await ReadPayloadAsync(reader, 2, jobId, sequence, cancellationToken, budget)));
            }
        }

        return jobs.Values.ToArray();
    }

    public async Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var budget = new SqlAgentJobPayloadReadBudget(_maxReadPayloadUtf8Bytes);
        using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        AgentRunJob? job = null;
        AgentJobIdempotency? idempotency = null;
        AgentJobDecisionIdempotency? decisionIdempotency = null;
        AgentResourceOwner? owner = null;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT TenantIdSha256, PrincipalIdSha256, Status, Payload,
                       CancellationRequested, NextAttemptAt, ParentJobId,
                       IdempotencyKeyHash, IdempotencyRequestHash,
                       DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash
                FROM agent.AgentJobs
                WHERE JobId = @JobId;
                """;
            AddJobId(command, jobId);
            await using var reader = await ExecutePayloadReaderAsync(command, cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                owner = ReadOwner(reader, 0, 1, jobId);
                job = DeserializeJob(
                    jobId,
                    owner,
                    reader.GetByte(2),
                    await ReadPayloadAsync(reader, 3, jobId, sequence: null, cancellationToken, budget),
                    reader.GetBoolean(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                    reader.IsDBNull(6) ? null : reader.GetGuid(6));
                idempotency = ReadIdempotency(reader, 7, 8);
                decisionIdempotency = ReadDecisionIdempotency(reader, 9, 10);
            }
        }

        if (job is null) return null;
        var events = await LoadRecentEventsAsync(connection, jobId, _maxEventsPerJob, cancellationToken, budget);
        return new AgentJobSnapshot(job, events.ToList())
        {
            Idempotency = idempotency,
            DecisionIdempotency = decisionIdempotency,
            Owner = owner ?? throw new InvalidOperationException($"SQL agent job {jobId} has no resource owner.")
        };
    }

    public async Task<IReadOnlyList<AgentJobEvent>> LoadEventsAsync(
        Guid jobId,
        long afterSequence,
        CancellationToken cancellationToken)
    {
        using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await LoadEventsAfterAsync(
            connection, jobId, afterSequence, maxCount: null, owner: null, cancellationToken);
    }

    public async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken)
    {
        if (maxCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Event page size must be positive.");

        using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await LoadEventsAfterAsync(
            connection, jobId, afterSequence, maxCount, owner: null, cancellationToken);
    }


    public async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        AgentResourceOwner owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (maxCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Event page size must be positive.");

        using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await LoadEventsAfterAsync(
            connection,
            jobId,
            afterSequence,
            maxCount,
            owner,
            cancellationToken);
    }

    public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
    {
        EnsureWritable();
        return SaveWithInsertRouteAsync(snapshot, DeploymentRoute, cancellationToken);
    }

    private Task<int> SaveLegacySnapshotsAsync(
        IReadOnlyList<AgentJobSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        if (snapshots.Count == 0) return Task.FromResult(0);

        foreach (var snapshot in snapshots)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ValidateSnapshot(snapshot);
        }

        var parentFirst = snapshots
            .OrderBy(snapshot => snapshot.Job.Attempt)
            .ThenBy(snapshot => snapshot.Job.CreatedAt)
            .ThenBy(snapshot => snapshot.Job.JobId)
            .ToArray();
        return SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.AgentJobStore,
            retryCancellationToken => SaveLegacySnapshotsOnceAsync(parentFirst, retryCancellationToken),
            cancellationToken);
    }

    private async Task<int> SaveLegacySnapshotsOnceAsync(
        IReadOnlyList<AgentJobSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        try
        {
            await using (var emptyStoreCommand = connection.CreateCommand())
            {
                emptyStoreCommand.Transaction = transaction;
                emptyStoreCommand.CommandText =
                    "SELECT COUNT_BIG(*) FROM agent.AgentJobs WITH (TABLOCKX, HOLDLOCK);";
                var existingCount = Convert.ToInt64(
                    await emptyStoreCommand.ExecuteScalarAsync(cancellationToken));
                if (existingCount != 0)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return 0;
                }
            }

            foreach (var snapshot in snapshots)
            {
                await SaveSnapshotInTransactionAsync(
                    connection,
                    transaction,
                    snapshot,
                    insertDeploymentRoute: null,
                    allowDecisionIdempotencyOnInsert: true,
                    cancellationToken);
                await InsertLegacyDecisionLedgerAsync(
                    connection,
                    transaction,
                    snapshot,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return snapshots.Count;
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    private static async Task InsertLegacyDecisionLedgerAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJobSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var idempotency = snapshot.DecisionIdempotency;
        var checkpoint = snapshot.Job.Result?.Approval;
        var history = checkpoint?.DecisionIdempotencyHistory ?? [];
        if (idempotency is null)
        {
            if (history.Count != 0)
            {
                throw new ArgumentException(
                    "Legacy decision history requires current idempotency metadata.",
                    nameof(snapshot));
            }
            return;
        }

        IReadOnlyList<ApprovalDecisionIdempotencyEntry> ledgerEntries;
        if (history.Count == 0)
        {
            if (checkpoint is not null && checkpoint.DecisionRetryGeneration != 0)
            {
                throw new ArgumentException(
                    "Legacy decision metadata without history cannot claim a retry generation.",
                    nameof(snapshot));
            }

            // Pre-ledger snapshots retain generation-zero replay identity. A null operation id
            // deliberately prevents an unproven later generation from being submitted.
            ledgerEntries =
            [
                new ApprovalDecisionIdempotencyEntry(
                    0,
                    idempotency.KeyHash,
                    idempotency.RequestHash,
                    DecisionOperationId: null)
            ];
        }
        else
        {
            if (checkpoint is null || checkpoint.DecisionRetryGeneration < 0)
            {
                throw new ArgumentException(
                    "Legacy decision history requires a valid approval checkpoint.",
                    nameof(snapshot));
            }

            var operationIds = new HashSet<Guid>();
            var keyHashes = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < history.Count; index++)
            {
                var entry = history[index];
                if (entry.RetryGeneration != index ||
                    !IsSha256Hex(entry.KeyHash) ||
                    !IsSha256Hex(entry.RequestHash) ||
                    !entry.DecisionOperationId.HasValue ||
                    entry.DecisionOperationId == Guid.Empty ||
                    !operationIds.Add(entry.DecisionOperationId.Value) ||
                    !keyHashes.Add(entry.KeyHash))
                {
                    throw new ArgumentException(
                        "Legacy decision history must be contiguous, unique, and canonical.",
                        nameof(snapshot));
                }
            }

            var latest = history[^1];
            if (!string.Equals(latest.KeyHash, idempotency.KeyHash, StringComparison.Ordinal) ||
                !string.Equals(latest.RequestHash, idempotency.RequestHash, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Legacy decision history does not match current idempotency metadata.",
                    nameof(snapshot));
            }

            var persistedGeneration = checkpoint.DecisionRetryGeneration == latest.RetryGeneration &&
                checkpoint.DecisionOperationId == latest.DecisionOperationId;
            var safeRetryReset = checkpoint.DecisionRetryGeneration == latest.RetryGeneration + 1 &&
                checkpoint.DecisionOperationId is null &&
                snapshot.Job.Status == AgentJobStatus.AwaitingApproval;
            if (!persistedGeneration && !safeRetryReset)
            {
                throw new ArgumentException(
                    "Legacy decision history does not match its current retry checkpoint.",
                    nameof(snapshot));
            }

            ledgerEntries = history;
        }

        foreach (var entry in ledgerEntries)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO agent.AgentJobDecisionIdempotencyLedger
                    (DecisionIdempotencyKeyHash, JobId, TenantIdSha256, PrincipalIdSha256,
                     DecisionIdempotencyRequestHash, RetryGeneration, DecisionOperationId, CreatedAt)
                VALUES
                    (@DecisionIdempotencyKeyHash, @JobId, @TenantIdSha256, @PrincipalIdSha256,
                     @DecisionIdempotencyRequestHash, @RetryGeneration, @DecisionOperationId, @CreatedAt);
                """;
            command.Parameters.Add(new SqlParameter("@DecisionIdempotencyKeyHash", SqlDbType.Char, 64)
            {
                Value = entry.KeyHash
            });
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
            {
                Value = snapshot.Job.JobId
            });
            command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64)
            {
                Value = snapshot.Owner.TenantIdSha256
            });
            command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64)
            {
                Value = snapshot.Owner.PrincipalIdSha256
            });
            command.Parameters.Add(new SqlParameter("@DecisionIdempotencyRequestHash", SqlDbType.Char, 64)
            {
                Value = entry.RequestHash
            });
            command.Parameters.Add(new SqlParameter("@RetryGeneration", SqlDbType.Int)
            {
                Value = entry.RetryGeneration
            });
            command.Parameters.Add(new SqlParameter("@DecisionOperationId", SqlDbType.UniqueIdentifier)
            {
                Value = entry.DecisionOperationId is { } operationId ? operationId : DBNull.Value
            });
            command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset)
            {
                Value = snapshot.Job.CreatedAt
            });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private Task SaveWithInsertRouteAsync(
        AgentJobSnapshot snapshot,
        AgentDeploymentRouteIdentity? insertDeploymentRoute,
        CancellationToken cancellationToken) =>
        SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.AgentJobStore,
            retryCancellationToken => SaveOnceAsync(snapshot, insertDeploymentRoute, retryCancellationToken),
            cancellationToken);

    private async Task SaveOnceAsync(
        AgentJobSnapshot snapshot,
        AgentDeploymentRouteIdentity? insertDeploymentRoute,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateSnapshot(snapshot);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            await SaveSnapshotInTransactionAsync(
                connection,
                transaction,
                snapshot,
                insertDeploymentRoute,
                allowDecisionIdempotencyOnInsert: false,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }


    private async Task SaveSnapshotInTransactionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJobSnapshot snapshot,
        AgentDeploymentRouteIdentity? insertDeploymentRoute,
        bool allowDecisionIdempotencyOnInsert,
        CancellationToken cancellationToken)
    {
        await AssertRetryLineageImmutableAsync(
            connection,
            transaction,
            snapshot,
            cancellationToken);
        await AssertDecisionIdempotencyImmutableAsync(
            connection,
            transaction,
            snapshot,
            allowDecisionIdempotencyOnInsert,
            cancellationToken);
        await AssertRetryParentTopologyAsync(
            connection,
            transaction,
            snapshot,
            cancellationToken);
        await AssertTerminalParentRegressionIsSafeAsync(
            connection,
            transaction,
            snapshot,
            cancellationToken);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

            UPDATE agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
            SET Status = @Status,
                Payload = @Payload,
                UpdatedAt = @Now,
                CancellationRequested = CASE
                    WHEN CancellationRequested = 1 THEN CAST(1 AS bit)
                    ELSE @CancellationRequested
                END,
                NextAttemptAt = @NextAttemptAt,
                LeaseOwner = NULL,
                LeaseExpiresAt = NULL
            WHERE JobId = @JobId
              AND TenantIdSha256 = @TenantIdSha256
              AND PrincipalIdSha256 = @PrincipalIdSha256
              AND
              (
                  (DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash)
                  OR (DecisionIdempotencyKeyHash IS NULL AND @DecisionIdempotencyKeyHash IS NULL)
              )
              AND
              (
                  (DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash)
                  OR (DecisionIdempotencyRequestHash IS NULL AND @DecisionIdempotencyRequestHash IS NULL)
              )
              AND (LeaseOwner IS NULL OR LeaseExpiresAt <= @Now);

            IF @@ROWCOUNT = 1
            BEGIN
                SELECT CAST(1 AS int);
                RETURN;
            END;

            IF EXISTS
            (
                SELECT 1
                FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK)
                WHERE JobId = @JobId
                  AND (TenantIdSha256 <> @TenantIdSha256 OR PrincipalIdSha256 <> @PrincipalIdSha256)
            )
                THROW 51029, 'The agent job resource owner is immutable.', 1;

            IF EXISTS
            (
                SELECT 1
                FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK)
                WHERE JobId = @JobId
                  AND TenantIdSha256 = @TenantIdSha256
                  AND PrincipalIdSha256 = @PrincipalIdSha256
                  AND
                  (
                      (DecisionIdempotencyKeyHash IS NULL AND @DecisionIdempotencyKeyHash IS NOT NULL)
                      OR (DecisionIdempotencyKeyHash IS NOT NULL AND @DecisionIdempotencyKeyHash IS NULL)
                      OR DecisionIdempotencyKeyHash <> @DecisionIdempotencyKeyHash
                      OR (DecisionIdempotencyRequestHash IS NULL AND @DecisionIdempotencyRequestHash IS NOT NULL)
                      OR (DecisionIdempotencyRequestHash IS NOT NULL AND @DecisionIdempotencyRequestHash IS NULL)
                      OR DecisionIdempotencyRequestHash <> @DecisionIdempotencyRequestHash
                  )
            )
                THROW 51048, 'Decision idempotency metadata is immutable outside the atomic decision submission boundary.', 1;

            IF EXISTS (SELECT 1 FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK) WHERE JobId = @JobId)
            BEGIN
                SELECT CAST(-1 AS int);
                RETURN;
            END;

            IF @AllowDecisionIdempotencyOnInsert = 0
               AND (@DecisionIdempotencyKeyHash IS NOT NULL OR @DecisionIdempotencyRequestHash IS NOT NULL)
                THROW 51048, 'A new job cannot contain decision idempotency metadata outside legacy import.', 1;

            INSERT INTO agent.AgentJobs
                (JobId, TenantIdSha256, PrincipalIdSha256, Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                 NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken, ParentJobId,
                 IdempotencyKeyHash, IdempotencyRequestHash,
                 DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash,
                 DeploymentRouteSchemaVersion, DeploymentRouteSha256)
            VALUES
                (@JobId, @TenantIdSha256, @PrincipalIdSha256, @Status, @Payload, @CreatedAt, @Now, @CancellationRequested,
                 @NextAttemptAt, NULL, NULL, 0, @ParentJobId, @IdempotencyKeyHash, @IdempotencyRequestHash,
                 @DecisionIdempotencyKeyHash, @DecisionIdempotencyRequestHash,
                 @DeploymentRouteSchemaVersion, @DeploymentRouteSha256);
            SELECT CAST(1 AS int);
            """;
        AddSnapshotParameters(command, snapshot);
        AddDeploymentRouteParameters(command, insertDeploymentRoute);
        command.Parameters.Add(new SqlParameter("@AllowDecisionIdempotencyOnInsert", SqlDbType.Bit)
        {
            Value = allowDecisionIdempotencyOnInsert
        });
        var result = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (result != 1)
            throw new InvalidOperationException(
                $"Agent job {snapshot.Job.JobId} has an active durable lease and cannot be saved without its fencing token.");

        await InsertNewEventsAsync(connection, transaction, snapshot, cancellationToken);
    }

    public async Task<bool> TryCreateAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        CancellationToken cancellationToken) =>
        (await TryCreateIdempotentAsync(
            snapshot,
            maxActiveJobs,
            int.MaxValue,
            cancellationToken)).Disposition == AgentJobCreateDisposition.Created;

    public Task<AgentJobCreateResult> TryCreateIdempotentAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        CancellationToken cancellationToken) =>
        TryCreateIdempotentAsync(snapshot, maxActiveJobs, int.MaxValue, cancellationToken);

    public async Task<AgentJobCreateResult> TryCreateIdempotentAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        int maxAttemptsPerLineage,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        try
        {
            return await SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
                SqlServerDeadlockRetryComponent.AgentJobStore,
                retryCancellationToken => TryCreateIdempotentOnceAsync(
                    snapshot,
                    maxActiveJobs,
                    maxAttemptsPerLineage,
                    retryCancellationToken),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlException exception)
        {
            _logger.LogError(
                "SQL job submission failed with error number {SqlErrorNumber}; admission is denied.",
                exception.Number);
            return AgentJobCreateResult.AdmissionDenied();
        }
    }

    private async Task<AgentJobCreateResult> TryCreateIdempotentOnceAsync(
        AgentJobSnapshot snapshot,
        int maxActiveJobs,
        int maxAttemptsPerLineage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateSnapshot(snapshot);
        if (snapshot.DecisionIdempotency is not null)
        {
            throw new ArgumentException(
                "A new job cannot already contain decision idempotency metadata.",
                nameof(snapshot));
        }
        if (snapshot.Job.Status != AgentJobStatus.Queued)
            throw new ArgumentException("Durable jobs must be created in Queued status.", nameof(snapshot));
        if (maxActiveJobs <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxActiveJobs), "Global admission capacity must be positive.");
        if (maxAttemptsPerLineage <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxAttemptsPerLineage),
                "Retry lineage attempt capacity must be positive.");
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        try
        {
            // This singleton row is the linearization point shared with the operator CAS procedure.
            // It must be locked before idempotency replay so Frozen cannot be bypassed by a retry.
            await using (var admissionCommand = connection.CreateCommand())
            {
                admissionCommand.Transaction = transaction;
                admissionCommand.CommandText = """
                    SELECT CASE WHEN Mode = CAST(0 AS tinyint) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
                    FROM agent.AgentSubmissionAdmissionControl WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
                    WHERE ControlId = CAST(1 AS tinyint);
                    """;
                var admissionResult = await admissionCommand.ExecuteScalarAsync(cancellationToken);
                if (admissionResult is null or DBNull || !Convert.ToBoolean(admissionResult))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return AgentJobCreateResult.AdmissionDenied();
                }
            }

            if (snapshot.Idempotency is { } idempotency)
            {
                Guid? existingJobId = null;
                string? existingRequestHash = null;
                await using (var idempotencyCommand = connection.CreateCommand())
                {
                    idempotencyCommand.Transaction = transaction;
                    idempotencyCommand.CommandText = """
                        SELECT JobId, TenantIdSha256, PrincipalIdSha256, IdempotencyRequestHash
                        FROM agent.AgentJobs WITH
                            (UPDLOCK, HOLDLOCK, INDEX(UX_AgentJobs_IdempotencyKeyHash))
                        WHERE IdempotencyKeyHash IS NOT NULL
                          AND IdempotencyKeyHash = @IdempotencyKeyHash
                        OPTION (RECOMPILE);
                        """;
                    idempotencyCommand.Parameters.Add(new SqlParameter(
                        "@IdempotencyKeyHash",
                        SqlDbType.Char,
                        64)
                    {
                        Value = idempotency.KeyHash
                    });

                    await using var reader = await idempotencyCommand.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        existingJobId = reader.GetGuid(0);
                        var existingOwner = ReadOwner(reader, 1, 2, existingJobId.Value);
                        if (existingOwner != snapshot.Owner)
                            throw new InvalidOperationException(
                                $"SQL agent job {existingJobId} idempotency owner does not match its namespaced key.");
                        existingRequestHash = reader.IsDBNull(3) ? null : reader.GetString(3);
                    }
                }

                if (existingJobId is { } replayJobId)
                {
                    if (!IsSha256Hex(existingRequestHash ?? string.Empty))
                        throw new InvalidOperationException(
                            $"SQL agent job {replayJobId} contains invalid idempotency metadata.");

                    if (!string.Equals(existingRequestHash, idempotency.RequestHash, StringComparison.Ordinal))
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        return AgentJobCreateResult.Conflict();
                    }

                    await transaction.CommitAsync(cancellationToken);
                    var replayed = await LoadJobAsync(replayJobId, cancellationToken)
                        ?? throw new InvalidOperationException(
                            $"SQL agent job {replayJobId} disappeared while replaying an idempotent submission.");
                    return AgentJobCreateResult.Replayed(replayed);
                }
            }

            await AssertRetryParentTopologyAsync(
                connection,
                transaction,
                snapshot,
                cancellationToken);

            if (snapshot.Job.ParentJobId is { } parentJobId)
            {
                Guid? existingSuccessorJobId = null;
                await using (var successorCommand = connection.CreateCommand())
                {
                    successorCommand.Transaction = transaction;
                    successorCommand.CommandText = """
                        SELECT JobId, TenantIdSha256, PrincipalIdSha256
                        FROM agent.AgentJobs WITH
                            (UPDLOCK, HOLDLOCK, INDEX(UX_AgentJobs_ParentJobId))
                        WHERE ParentJobId IS NOT NULL
                          AND ParentJobId = @ParentJobId
                        OPTION (RECOMPILE);
                        """;
                    successorCommand.Parameters.Add(new SqlParameter(
                        "@ParentJobId",
                        SqlDbType.UniqueIdentifier)
                    {
                        Value = parentJobId
                    });

                    await using var reader = await successorCommand.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        existingSuccessorJobId = reader.GetGuid(0);
                        var existingSuccessorOwner = ReadOwner(reader, 1, 2, existingSuccessorJobId.Value);
                        if (existingSuccessorOwner != snapshot.Owner)
                            throw new InvalidOperationException(
                                $"Retry successor {existingSuccessorJobId} belongs to a different resource owner.");
                    }
                }

                if (existingSuccessorJobId is { } successorJobId)
                {
                    await transaction.CommitAsync(cancellationToken);
                    var successor = await LoadJobAsync(successorJobId, cancellationToken)
                        ?? throw new InvalidOperationException(
                            "The persisted retry successor disappeared while resolving a lineage conflict.");
                    return AgentJobCreateResult.SuccessorExists(successor);
                }

                if (snapshot.Job.Attempt > maxAttemptsPerLineage)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return AgentJobCreateResult.RetryAttemptLimitExceeded();
                }
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SET NOCOUNT ON;

                -- HOLDLOCK/SERIALIZABLE takes a key-range update lock even when the active set is empty.
                -- Every creator uses the same admission index, making count + insert globally atomic.
                DECLARE @ActiveJobs bigint;
                SELECT @ActiveJobs = COUNT_BIG(*)
                FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, INDEX(IX_AgentJobs_Admission))
                WHERE Status IN (@QueuedStatus, @RunningStatus);

                IF @ActiveJobs >= @MaxActiveJobs
                BEGIN
                    SELECT CAST(0 AS bit);
                    RETURN;
                END;

                IF EXISTS (SELECT 1 FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK) WHERE JobId = @JobId)
                    THROW 51000, 'The agent job identifier already exists.', 1;

                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                INSERT INTO agent.AgentJobs
                    (JobId, TenantIdSha256, PrincipalIdSha256, Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                     NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken, ParentJobId,
                     IdempotencyKeyHash, IdempotencyRequestHash,
                     DeploymentRouteSchemaVersion, DeploymentRouteSha256)
                VALUES
                    (@JobId, @TenantIdSha256, @PrincipalIdSha256, @Status, @Payload, @CreatedAt, @Now, @CancellationRequested,
                     @NextAttemptAt, NULL, NULL, 0, @ParentJobId, @IdempotencyKeyHash, @IdempotencyRequestHash,
                     @DeploymentRouteSchemaVersion, @DeploymentRouteSha256);

                SELECT CAST(1 AS bit);
                """;
            AddSnapshotParameters(command, snapshot);
            AddDeploymentRouteParameters(command, DeploymentRoute);
            command.Parameters.Add(new SqlParameter("@MaxActiveJobs", SqlDbType.Int) { Value = maxActiveJobs });
            command.Parameters.Add(new SqlParameter("@QueuedStatus", SqlDbType.TinyInt) { Value = QueuedStatus });
            command.Parameters.Add(new SqlParameter("@RunningStatus", SqlDbType.TinyInt) { Value = RunningStatus });

            var created = Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken));
            if (!created)
            {
                await transaction.RollbackAsync(cancellationToken);
                return AgentJobCreateResult.CapacityExceeded();
            }

            await InsertNewEventsAsync(connection, transaction, snapshot, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return AgentJobCreateResult.Created(snapshot);
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    public async Task<AgentJobLease?> TryClaimNextAsync(
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        ValidateLeaseOwner(leaseOwner);
        var leaseDurationMilliseconds = GetLeaseDurationMilliseconds(leaseDuration);

        using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            AgentJobLeaseClaimResponse? response;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
                    SET NOCOUNT ON;
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

                    ;WITH Candidate AS
                    (
                        SELECT TOP (1) JobId, TenantIdSha256, PrincipalIdSha256, Status, Payload, UpdatedAt, CancellationRequested,
                                       NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken, ParentJobId,
                                       DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash
                        FROM agent.AgentJobs WITH
                            (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK, INDEX(IX_AgentJobs_Claim))
                        WHERE DeploymentRouteSchemaVersion = @DeploymentRouteSchemaVersion
                          AND DeploymentRouteSha256 = @DeploymentRouteSha256
                          AND
                          (
                              Status = @QueuedStatus
                              OR
                              (
                                  Status = @RunningStatus
                                  AND (LeaseExpiresAt IS NULL OR LeaseExpiresAt <= @Now)
                                  AND
                                  (
                                      CancellationRequested = 1
                                      OR NextAttemptAt IS NULL
                                      OR NextAttemptAt <= @Now
                                  )
                              )
                          )
                          AND FencingToken < @MaximumFencingToken
                        ORDER BY CreatedAt, JobId
                    )
                    UPDATE Candidate
                    SET Status = @RunningStatus,
                        Payload = JSON_MODIFY(
                            JSON_MODIFY(Payload, N'$.status', N'Running'),
                            N'$.nextAttemptAt',
                            NULL),
                        UpdatedAt = @Now,
                        NextAttemptAt = NULL,
                        LeaseOwner = @LeaseOwner,
                        LeaseExpiresAt = DATEADD(MILLISECOND, @LeaseDurationMilliseconds, @Now),
                        FencingToken = FencingToken + 1
                    OUTPUT inserted.JobId AS JobId,
                           inserted.TenantIdSha256 AS TenantIdSha256,
                           inserted.PrincipalIdSha256 AS PrincipalIdSha256,
                           inserted.Status AS Status,
                           inserted.Payload AS Payload,
                           inserted.LeaseOwner AS LeaseOwner,
                           deleted.FencingToken AS PreviousFencingToken,
                           inserted.FencingToken AS FencingToken,
                           CAST(@Now AS datetimeoffset(7)) AS LeaseIssuedAt,
                           inserted.LeaseExpiresAt AS LeaseExpiresAt,
                           inserted.CancellationRequested AS CancellationRequested,
                           inserted.ParentJobId AS ParentJobId,
                           inserted.DecisionIdempotencyKeyHash AS DecisionIdempotencyKeyHash,
                           inserted.DecisionIdempotencyRequestHash AS DecisionIdempotencyRequestHash;

                    IF @@ROWCOUNT = 0
                       AND EXISTS
                       (
                           SELECT 1
                           FROM agent.AgentJobs WITH
                               (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK, INDEX(IX_AgentJobs_Claim))
                           WHERE DeploymentRouteSchemaVersion = @DeploymentRouteSchemaVersion
                             AND DeploymentRouteSha256 = @DeploymentRouteSha256
                             AND
                             (
                                 Status = @QueuedStatus
                                 OR
                                 (
                                     Status = @RunningStatus
                                     AND (LeaseExpiresAt IS NULL OR LeaseExpiresAt <= @Now)
                                     AND
                                     (
                                         CancellationRequested = 1
                                         OR NextAttemptAt IS NULL
                                         OR NextAttemptAt <= @Now
                                     )
                                 )
                             )
                             AND FencingToken = @MaximumFencingToken
                       )
                        THROW 51282, 'The durable agent job fencing token capacity is exhausted.', 1;
                    """;
                command.Parameters.Add(new SqlParameter("@QueuedStatus", SqlDbType.TinyInt) { Value = QueuedStatus });
                command.Parameters.Add(new SqlParameter("@RunningStatus", SqlDbType.TinyInt) { Value = RunningStatus });
                command.Parameters.Add(new SqlParameter("@MaximumFencingToken", SqlDbType.BigInt) { Value = long.MaxValue });
                AddDeploymentRouteParameters(command, DeploymentRoute);
                command.Parameters.Add(CreateLeaseOwnerParameter(leaseOwner));
                command.Parameters.Add(new SqlParameter("@LeaseDurationMilliseconds", SqlDbType.Int)
                {
                    Value = leaseDurationMilliseconds
                });

                await using var reader = await ExecutePayloadReaderAsync(command, cancellationToken);
                response = await ReadAgentJobLeaseClaimResponseAsync(reader, cancellationToken,
                    Math.Min(_maxJobPayloadUtf8Bytes, _maxReadPayloadUtf8Bytes));
            }

            if (response is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            ValidateAgentJobLeaseClaimContext(
                response,
                leaseOwner,
                expectedJobId: null,
                expectedOwner: null,
                leaseDurationMilliseconds,
                AgentJobStatus.Running);
            var lease = await MaterializeClaimedLeaseAsync(
                connection,
                transaction,
                response,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return lease;
        }
        catch (SqlException exception) when (exception.Number == FencingTokenExhaustedErrorNumber)
        {
            await TryRollbackAsync(transaction);
            throw new AgentJobFencingTokenExhaustedException();
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    public Task<AgentJobDecisionStoreResult> SubmitDecisionAsync(
        AgentJobDecisionSubmission submission,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        return SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.AgentJobStore,
            retryCancellationToken => SubmitDecisionOnceAsync(submission, retryCancellationToken),
            cancellationToken);
    }

    private async Task<AgentJobDecisionStoreResult> SubmitDecisionOnceAsync(
        AgentJobDecisionSubmission submission,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submission);
        ArgumentNullException.ThrowIfNull(submission.Owner);
        ArgumentNullException.ThrowIfNull(submission.Idempotency);
        if (submission.JobId == Guid.Empty)
            throw new ArgumentException("A decision submission requires a non-empty job identifier.", nameof(submission));
        ValidateDecisionIdempotency(submission.Idempotency);

        var candidate = submission.Candidate;
        if (candidate is not null)
        {
            ValidateSnapshot(candidate);
            if (candidate.Job.JobId != submission.JobId ||
                candidate.Owner != submission.Owner ||
                candidate.DecisionIdempotency != submission.Idempotency ||
                !IsDecisionStatus(candidate.Job.Status))
            {
                throw new ArgumentException(
                    "The prepared decision snapshot does not match its durable submission.",
                    nameof(submission));
            }
        }

        var persistenceCandidate = candidate is null
            ? null
            : PrepareDecisionCandidateForPersistence(candidate, submission.Idempotency);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            AgentJobDecisionDisposition disposition;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandType = CommandType.StoredProcedure;
                command.CommandText = "agent.SubmitAgentJobDecision";
                AddJobId(command, submission.JobId);
                AddOwner(command, submission.Owner);
                command.Parameters.Add(new SqlParameter("@DecisionIdempotencyKeyHash", SqlDbType.Char, 64)
                {
                    Value = submission.Idempotency.KeyHash
                });
                command.Parameters.Add(new SqlParameter("@DecisionIdempotencyRequestHash", SqlDbType.Char, 64)
                {
                    Value = submission.Idempotency.RequestHash
                });
                command.Parameters.Add(new SqlParameter("@DecisionRetryGeneration", SqlDbType.Int)
                {
                    Value = persistenceCandidate?.Job.Result?.Approval?.DecisionRetryGeneration is { } generation
                        ? generation
                        : DBNull.Value
                });
                command.Parameters.Add(new SqlParameter("@DecisionOperationId", SqlDbType.UniqueIdentifier)
                {
                    Value = persistenceCandidate?.Job.Result?.Approval?.DecisionOperationId is { } operationId
                        ? operationId
                        : DBNull.Value
                });
                command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt)
                {
                    Value = persistenceCandidate is null ? DBNull.Value : (int)persistenceCandidate.Job.Status
                });
                command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1)
                {
                    Value = persistenceCandidate is null
                        ? DBNull.Value
                        : SerializeJobPayload(persistenceCandidate.Job)
                });
                command.Parameters.Add(new SqlParameter("@CancellationRequested", SqlDbType.Bit)
                {
                    Value = persistenceCandidate is null
                        ? DBNull.Value
                        : persistenceCandidate.Job.CancellationRequested
                });
                command.Parameters.Add(new SqlParameter("@NextAttemptAt", SqlDbType.DateTimeOffset)
                {
                    Value = persistenceCandidate?.Job.NextAttemptAt is { } nextAttemptAt
                        ? nextAttemptAt
                        : DBNull.Value
                });
                command.Parameters.Add(new SqlParameter("@AwaitingApprovalStatus", SqlDbType.TinyInt)
                {
                    Value = AwaitingApprovalStatus
                });
                command.Parameters.Add(new SqlParameter("@ApprovalIntegratingStatus", SqlDbType.TinyInt)
                {
                    Value = ApprovalIntegratingStatus
                });
                command.Parameters.Add(new SqlParameter("@RejectingStatus", SqlDbType.TinyInt)
                {
                    Value = RejectingStatus
                });
                await using var reader = await command.ExecuteReaderAsync(
                    CommandBehavior.Default,
                    cancellationToken);
                disposition = await ReadDecisionDispositionAsync(reader, cancellationToken);
            }

            if (disposition == AgentJobDecisionDisposition.Submitted)
            {
                if (persistenceCandidate is null)
                    throw new InvalidOperationException("SQL accepted a decision without a prepared snapshot.");
                await InsertNewEventsAsync(connection, transaction, persistenceCandidate, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            if (disposition is AgentJobDecisionDisposition.NotFound or
                AgentJobDecisionDisposition.IdempotencyConflict)
            {
                return new AgentJobDecisionStoreResult(disposition);
            }

            var authoritative = await LoadJobAsync(submission.JobId, cancellationToken);
            if (authoritative is null || authoritative.Owner != submission.Owner)
            {
                throw new InvalidOperationException(
                    "The durable decision transaction committed but its authoritative job could not be reloaded.");
            }
            return new AgentJobDecisionStoreResult(disposition, authoritative);
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    internal static async Task<AgentJobDecisionDisposition> ReadDecisionDispositionAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.FieldCount != 1)
        {
            throw InvalidDecisionResponse(
                $"expected exactly one column but received {reader.FieldCount}.");
        }

        if (!reader.GetName(0).Equals("Disposition", StringComparison.Ordinal))
        {
            throw InvalidDecisionResponse(
                $"expected the column name Disposition but received {reader.GetName(0)}.");
        }

        if (reader.GetFieldType(0) != typeof(int))
        {
            throw InvalidDecisionResponse(
                $"expected Disposition to use CLR type Int32 but received {reader.GetFieldType(0).Name}.");
        }

        if (!await reader.ReadAsync(cancellationToken))
            throw InvalidDecisionResponse("expected exactly one row but received none.");
        if (reader.IsDBNull(0))
            throw InvalidDecisionResponse("Disposition must not be null.");

        var dispositionValue = reader.GetInt32(0);
        if (await reader.ReadAsync(cancellationToken))
            throw InvalidDecisionResponse("expected exactly one row but received more than one.");
        if (await reader.NextResultAsync(cancellationToken))
            throw InvalidDecisionResponse("received an unexpected additional result set.");
        if (!Enum.IsDefined(typeof(AgentJobDecisionDisposition), dispositionValue))
        {
            throw InvalidDecisionResponse(
                $"Disposition value {dispositionValue} is outside the supported protocol range.");
        }

        return (AgentJobDecisionDisposition)dispositionValue;
    }

    private static InvalidDataException InvalidDecisionResponse(string detail) =>
        new($"agent.SubmitAgentJobDecision returned an invalid response: {detail}");

    public Task<bool> TrySubmitDecisionAsync(
        AgentJobSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        return SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.AgentJobStore,
            retryCancellationToken => TrySubmitDecisionOnceAsync(snapshot, retryCancellationToken),
            cancellationToken);
    }

    private async Task<bool> TrySubmitDecisionOnceAsync(
        AgentJobSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateSnapshot(snapshot);
        RejectDecisionIdempotencyOnLegacyDecisionBoundary(snapshot);
        if (!IsDecisionStatus(snapshot.Job.Status))
            throw new ArgumentException("A decision intent must use ApprovalIntegrating or Rejecting status.", nameof(snapshot));

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            await AssertRetryLineageImmutableAsync(
                connection,
                transaction,
                snapshot,
                cancellationToken);

            int affected;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SET NOCOUNT ON;
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

                    UPDATE agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
                    SET Status = @Status,
                        Payload = @Payload,
                        UpdatedAt = @Now,
                        CancellationRequested = @CancellationRequested,
                        NextAttemptAt = @NextAttemptAt,
                        LeaseOwner = NULL,
                        LeaseExpiresAt = NULL
                    WHERE JobId = @JobId
                      AND TenantIdSha256 = @TenantIdSha256
                      AND PrincipalIdSha256 = @PrincipalIdSha256
                      AND Status = @AwaitingApprovalStatus
                      AND CancellationRequested = 0
                      AND DecisionIdempotencyKeyHash IS NULL
                      AND DecisionIdempotencyRequestHash IS NULL
                      AND (LeaseOwner IS NULL OR LeaseExpiresAt <= @Now);

                    SELECT @@ROWCOUNT;
                    """;
                AddSnapshotParameters(command, snapshot, includeCreatedAt: false);
                command.Parameters.Add(new SqlParameter("@AwaitingApprovalStatus", SqlDbType.TinyInt)
                {
                    Value = AwaitingApprovalStatus
                });
                affected = Convert.ToInt32(
                    await command.ExecuteScalarAsync(cancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture);
            }

            if (affected != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await InsertNewEventsAsync(connection, transaction, snapshot, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }
    public Task<AgentJobLease?> TryBeginDecisionAsync(
        AgentJobSnapshot snapshot,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        return SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.AgentJobStore,
            retryCancellationToken => TryBeginDecisionOnceAsync(
                snapshot,
                leaseOwner,
                leaseDuration,
                retryCancellationToken),
            cancellationToken);
    }

    private async Task<AgentJobLease?> TryBeginDecisionOnceAsync(
        AgentJobSnapshot snapshot,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateSnapshot(snapshot);
        RejectDecisionIdempotencyOnLegacyDecisionBoundary(snapshot);
        ValidateLeaseOwner(leaseOwner);
        if (!IsDecisionStatus(snapshot.Job.Status))
            throw new ArgumentException("A decision intent must use ApprovalIntegrating or Rejecting status.", nameof(snapshot));
        var leaseDurationMilliseconds = GetLeaseDurationMilliseconds(leaseDuration);

        using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            await AssertRetryLineageImmutableAsync(
                connection,
                transaction,
                snapshot,
                cancellationToken);

            AgentJobLeaseClaimResponse? response;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SET NOCOUNT ON;
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

                    UPDATE agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
                    SET Status = @Status,
                        Payload = @Payload,
                        UpdatedAt = @Now,
                        CancellationRequested = @CancellationRequested,
                        NextAttemptAt = @NextAttemptAt,
                        LeaseOwner = @LeaseOwner,
                        LeaseExpiresAt = DATEADD(MILLISECOND, @LeaseDurationMilliseconds, @Now),
                        FencingToken = FencingToken + 1
                    OUTPUT inserted.JobId AS JobId,
                           inserted.TenantIdSha256 AS TenantIdSha256,
                           inserted.PrincipalIdSha256 AS PrincipalIdSha256,
                           inserted.Status AS Status,
                           inserted.Payload AS Payload,
                           inserted.LeaseOwner AS LeaseOwner,
                           deleted.FencingToken AS PreviousFencingToken,
                           inserted.FencingToken AS FencingToken,
                           CAST(@Now AS datetimeoffset(7)) AS LeaseIssuedAt,
                           inserted.LeaseExpiresAt AS LeaseExpiresAt,
                           inserted.CancellationRequested AS CancellationRequested,
                           inserted.ParentJobId AS ParentJobId,
                           inserted.DecisionIdempotencyKeyHash AS DecisionIdempotencyKeyHash,
                           inserted.DecisionIdempotencyRequestHash AS DecisionIdempotencyRequestHash
                    WHERE JobId = @JobId
                      AND TenantIdSha256 = @TenantIdSha256
                      AND PrincipalIdSha256 = @PrincipalIdSha256
                      AND Status = @AwaitingApprovalStatus
                      AND CancellationRequested = 0
                      AND DecisionIdempotencyKeyHash IS NULL
                      AND DecisionIdempotencyRequestHash IS NULL
                      AND (LeaseOwner IS NULL OR LeaseExpiresAt <= @Now)
                      AND FencingToken < @MaximumFencingToken;

                    IF @@ROWCOUNT = 0
                       AND EXISTS
                       (
                           SELECT 1
                           FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
                           WHERE JobId = @JobId
                             AND TenantIdSha256 = @TenantIdSha256
                             AND PrincipalIdSha256 = @PrincipalIdSha256
                             AND Status = @AwaitingApprovalStatus
                             AND CancellationRequested = 0
                             AND DecisionIdempotencyKeyHash IS NULL
                             AND DecisionIdempotencyRequestHash IS NULL
                             AND (LeaseOwner IS NULL OR LeaseExpiresAt <= @Now)
                             AND FencingToken = @MaximumFencingToken
                       )
                        THROW 51282, 'The durable agent job fencing token capacity is exhausted.', 1;
                    """;
                AddSnapshotParameters(command, snapshot, includeCreatedAt: false);
                command.Parameters.Add(new SqlParameter("@AwaitingApprovalStatus", SqlDbType.TinyInt) { Value = AwaitingApprovalStatus });
                command.Parameters.Add(new SqlParameter("@MaximumFencingToken", SqlDbType.BigInt) { Value = long.MaxValue });
                command.Parameters.Add(CreateLeaseOwnerParameter(leaseOwner));
                command.Parameters.Add(new SqlParameter("@LeaseDurationMilliseconds", SqlDbType.Int) { Value = leaseDurationMilliseconds });

                await using var reader = await ExecutePayloadReaderAsync(command, cancellationToken);
                response = await ReadAgentJobLeaseClaimResponseAsync(reader, cancellationToken,
                    Math.Min(_maxJobPayloadUtf8Bytes, _maxReadPayloadUtf8Bytes));
            }

            if (response is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            ValidateAgentJobLeaseClaimContext(
                response,
                leaseOwner,
                snapshot.Job.JobId,
                snapshot.Owner,
                leaseDurationMilliseconds,
                snapshot.Job.Status);
            await InsertNewEventsAsync(connection, transaction, snapshot, cancellationToken);
            var lease = await MaterializeClaimedLeaseAsync(
                connection,
                transaction,
                response,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return lease;
        }
        catch (SqlException exception) when (exception.Number == FencingTokenExhaustedErrorNumber)
        {
            await TryRollbackAsync(transaction);
            throw new AgentJobFencingTokenExhaustedException();
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    public Task<AgentJobLease?> TryClaimDecisionAsync(
        Guid jobId,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        TryClaimDecisionCoreAsync(jobId, leaseOwner, leaseDuration, cancellationToken);

    public Task<AgentJobLease?> TryClaimNextDecisionAsync(
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken) =>
        TryClaimDecisionCoreAsync(null, leaseOwner, leaseDuration, cancellationToken);

    private async Task<AgentJobLease?> TryClaimDecisionCoreAsync(
        Guid? requestedJobId,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        ValidateLeaseOwner(leaseOwner);
        var leaseDurationMilliseconds = GetLeaseDurationMilliseconds(leaseDuration);
        using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            AgentJobLeaseClaimResponse? response;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
                    SET NOCOUNT ON;
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

                    ;WITH Candidate AS
                    (
                        SELECT TOP (1) JobId, TenantIdSha256, PrincipalIdSha256, Status, Payload, UpdatedAt, CancellationRequested,
                                       LeaseOwner, LeaseExpiresAt, FencingToken, ParentJobId,
                                       DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash
                        FROM agent.AgentJobs WITH
                            (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK, INDEX(IX_AgentJobs_DecisionClaim))
                        WHERE DeploymentRouteSchemaVersion = @DeploymentRouteSchemaVersion
                          AND DeploymentRouteSha256 = @DeploymentRouteSha256
                          AND Status IN (@ApprovalIntegratingStatus, @RejectingStatus)
                          AND (LeaseOwner IS NULL OR LeaseExpiresAt <= @Now)
                          AND (@RequestedJobId IS NULL OR JobId = @RequestedJobId)
                          AND FencingToken < @MaximumFencingToken
                        ORDER BY UpdatedAt, JobId
                    )
                    UPDATE Candidate
                    SET UpdatedAt = @Now,
                        LeaseOwner = @LeaseOwner,
                        LeaseExpiresAt = DATEADD(MILLISECOND, @LeaseDurationMilliseconds, @Now),
                        FencingToken = FencingToken + 1
                    OUTPUT inserted.JobId AS JobId,
                           inserted.TenantIdSha256 AS TenantIdSha256,
                           inserted.PrincipalIdSha256 AS PrincipalIdSha256,
                           inserted.Status AS Status,
                           inserted.Payload AS Payload,
                           inserted.LeaseOwner AS LeaseOwner,
                           deleted.FencingToken AS PreviousFencingToken,
                           inserted.FencingToken AS FencingToken,
                           CAST(@Now AS datetimeoffset(7)) AS LeaseIssuedAt,
                           inserted.LeaseExpiresAt AS LeaseExpiresAt,
                           inserted.CancellationRequested AS CancellationRequested,
                           inserted.ParentJobId AS ParentJobId,
                           inserted.DecisionIdempotencyKeyHash AS DecisionIdempotencyKeyHash,
                           inserted.DecisionIdempotencyRequestHash AS DecisionIdempotencyRequestHash;

                    IF @@ROWCOUNT = 0
                       AND EXISTS
                       (
                           SELECT 1
                           FROM agent.AgentJobs WITH
                               (UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK, INDEX(IX_AgentJobs_DecisionClaim))
                           WHERE DeploymentRouteSchemaVersion = @DeploymentRouteSchemaVersion
                             AND DeploymentRouteSha256 = @DeploymentRouteSha256
                             AND Status IN (@ApprovalIntegratingStatus, @RejectingStatus)
                             AND (LeaseOwner IS NULL OR LeaseExpiresAt <= @Now)
                             AND (@RequestedJobId IS NULL OR JobId = @RequestedJobId)
                             AND FencingToken = @MaximumFencingToken
                       )
                        THROW 51282, 'The durable agent job fencing token capacity is exhausted.', 1;
                    """;
                command.Parameters.Add(new SqlParameter("@ApprovalIntegratingStatus", SqlDbType.TinyInt) { Value = ApprovalIntegratingStatus });
                command.Parameters.Add(new SqlParameter("@RejectingStatus", SqlDbType.TinyInt) { Value = RejectingStatus });
                command.Parameters.Add(new SqlParameter("@MaximumFencingToken", SqlDbType.BigInt) { Value = long.MaxValue });
                AddDeploymentRouteParameters(command, DeploymentRoute);
                command.Parameters.Add(new SqlParameter("@RequestedJobId", SqlDbType.UniqueIdentifier)
                {
                    Value = requestedJobId is { } value ? value : DBNull.Value
                });
                command.Parameters.Add(CreateLeaseOwnerParameter(leaseOwner));
                command.Parameters.Add(new SqlParameter("@LeaseDurationMilliseconds", SqlDbType.Int) { Value = leaseDurationMilliseconds });

                await using var reader = await ExecutePayloadReaderAsync(command, cancellationToken);
                response = await ReadAgentJobLeaseClaimResponseAsync(reader, cancellationToken,
                    Math.Min(_maxJobPayloadUtf8Bytes, _maxReadPayloadUtf8Bytes));
            }

            if (response is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            ValidateAgentJobLeaseClaimContext(
                response,
                leaseOwner,
                requestedJobId,
                expectedOwner: null,
                leaseDurationMilliseconds,
                AgentJobStatus.ApprovalIntegrating,
                AgentJobStatus.Rejecting);
            var lease = await MaterializeClaimedLeaseAsync(
                connection,
                transaction,
                response,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return lease;
        }
        catch (SqlException exception) when (exception.Number == FencingTokenExhaustedErrorNumber)
        {
            await TryRollbackAsync(transaction);
            throw new AgentJobFencingTokenExhaustedException();
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }
    public async Task<AgentJobLeaseRenewalStatus> RenewLeaseAsync(
        Guid jobId,
        string leaseOwner,
        long fencingToken,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        ValidateLeaseOwner(leaseOwner);
        if (fencingToken <= 0) return AgentJobLeaseRenewalStatus.Lost;
        var leaseDurationMilliseconds = GetLeaseDurationMilliseconds(leaseDuration);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            AgentJobLeaseRenewalResponse? response;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    SET NOCOUNT ON;
                    DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

                    UPDATE agent.AgentJobs WITH (ROWLOCK)
                    SET LeaseExpiresAt = DATEADD(MILLISECOND, @LeaseDurationMilliseconds, @Now),
                        UpdatedAt = @Now
                    OUTPUT inserted.JobId AS JobId,
                           inserted.Status AS Status,
                           inserted.LeaseOwner AS LeaseOwner,
                           inserted.FencingToken AS FencingToken,
                           CAST(@Now AS datetimeoffset(7)) AS LeaseRenewedAt,
                           inserted.LeaseExpiresAt AS LeaseExpiresAt,
                           inserted.CancellationRequested AS CancellationRequested
                    WHERE JobId = @JobId
                      AND Status IN (@RunningStatus, @ApprovalIntegratingStatus, @RejectingStatus)
                      AND LeaseOwner = @LeaseOwner
                      AND FencingToken = @FencingToken
                      AND LeaseExpiresAt > @Now;
                    """;
                AddJobId(command, jobId);
                command.Parameters.Add(new SqlParameter("@RunningStatus", SqlDbType.TinyInt) { Value = RunningStatus });
                command.Parameters.Add(new SqlParameter("@ApprovalIntegratingStatus", SqlDbType.TinyInt) { Value = ApprovalIntegratingStatus });
                command.Parameters.Add(new SqlParameter("@RejectingStatus", SqlDbType.TinyInt) { Value = RejectingStatus });
                command.Parameters.Add(CreateLeaseOwnerParameter(leaseOwner));
                command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = fencingToken });
                command.Parameters.Add(new SqlParameter("@LeaseDurationMilliseconds", SqlDbType.Int)
                {
                    Value = leaseDurationMilliseconds
                });

                await using var reader = await command.ExecuteReaderAsync(
                    CommandBehavior.Default,
                    cancellationToken);
                response = await ReadAgentJobLeaseRenewalResponseAsync(reader, cancellationToken);
            }

            if (response is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return AgentJobLeaseRenewalStatus.Lost;
            }

            ValidateAgentJobLeaseRenewalContext(
                response,
                jobId,
                leaseOwner,
                fencingToken,
                leaseDurationMilliseconds);
            await transaction.CommitAsync(cancellationToken);
            return response.CancellationRequested
                ? AgentJobLeaseRenewalStatus.CancellationRequested
                : AgentJobLeaseRenewalStatus.Renewed;
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    public Task<bool> SaveLeasedAsync(
        AgentJobSnapshot snapshot,
        string leaseOwner,
        long fencingToken,
        bool releaseLease,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        return SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.AgentJobStore,
            retryCancellationToken => SaveLeasedOnceAsync(
                snapshot,
                leaseOwner,
                fencingToken,
                releaseLease,
                retryCancellationToken),
            cancellationToken);
    }

    private async Task<bool> SaveLeasedOnceAsync(
        AgentJobSnapshot snapshot,
        string leaseOwner,
        long fencingToken,
        bool releaseLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateSnapshot(snapshot);
        ValidateLeaseOwner(leaseOwner);
        if (fencingToken <= 0) return false;
        if (!releaseLease && !IsLeaseExecutionStatus(snapshot.Job.Status))
            throw new ArgumentException("A leased save may retain its lease only in an execution state.", nameof(releaseLease));
        if (!releaseLease && snapshot.Job.NextAttemptAt is not null)
            throw new ArgumentException("A scheduled retry must release its execution lease.", nameof(releaseLease));
        var cancellationAcknowledgementEvent = ValidateCancellationAcknowledgementSnapshot(snapshot, releaseLease);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            await AssertRetryLineageImmutableAsync(
                connection,
                transaction,
                snapshot,
                cancellationToken);
            await AssertDecisionIdempotencyImmutableAsync(
                connection,
                transaction,
                snapshot,
                allowOnInsert: false,
                cancellationToken);

            var cancellationAcknowledgementValidated = false;
            if (cancellationAcknowledgementEvent is not null)
            {
                await NormalizeCancelledRunFinalizationSnapshotAsync(
                    connection,
                    transaction,
                    snapshot.Job.JobId,
                    leaseOwner,
                    fencingToken,
                    cancellationToken);
                cancellationAcknowledgementValidated = await AssertCancellationAcknowledgementAsync(
                    connection,
                    transaction,
                    snapshot.Job.JobId,
                    leaseOwner,
                    fencingToken,
                    cancellationAcknowledgementEvent,
                    cancellationToken);
                if (!cancellationAcknowledgementValidated)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return false;
                }
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SET NOCOUNT ON;
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

                UPDATE agent.AgentJobs WITH (UPDLOCK, ROWLOCK)
                SET Status = @Status,
                    Payload = CASE
                        WHEN CancellationRequested = 1
                            THEN JSON_MODIFY(@Payload, N'$.cancellationRequested', CAST(1 AS bit))
                        ELSE @Payload
                    END,
                    UpdatedAt = @Now,
                    CancellationRequested = CASE
                        WHEN CancellationRequested = 1 THEN CAST(1 AS bit)
                        ELSE @CancellationRequested
                    END,
                    NextAttemptAt = @NextAttemptAt,
                    LeaseOwner = CASE WHEN @ReleaseLease = 1 THEN NULL ELSE LeaseOwner END,
                    LeaseExpiresAt = CASE WHEN @ReleaseLease = 1 THEN NULL ELSE LeaseExpiresAt END
                OUTPUT inserted.JobId AS JobId,
                       inserted.Status AS Status,
                       inserted.LeaseOwner AS LeaseOwner,
                       inserted.FencingToken AS FencingToken,
                       inserted.CancellationRequested AS CancellationRequested,
                       CAST(1 AS bit) AS Saved
                WHERE JobId = @JobId
                  AND TenantIdSha256 = @TenantIdSha256
                  AND PrincipalIdSha256 = @PrincipalIdSha256
                  AND
                  (
                      (DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash)
                      OR (DecisionIdempotencyKeyHash IS NULL AND @DecisionIdempotencyKeyHash IS NULL)
                  )
                  AND
                  (
                      (DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash)
                      OR (DecisionIdempotencyRequestHash IS NULL AND @DecisionIdempotencyRequestHash IS NULL)
                  )
                  AND Status IN (@RunningStatus, @ApprovalIntegratingStatus, @RejectingStatus)
                  AND LeaseOwner = @LeaseOwner
                  AND FencingToken = @FencingToken
                  AND LeaseExpiresAt > @Now
                  AND
                  (
                      CancellationRequested = 0
                      OR @Status = @RunningStatus
                      OR (@Status = @CancelledStatus AND @CancellationAcknowledgementValidated = 1)
                  );
                """;
            AddSnapshotParameters(command, snapshot, includeCreatedAt: false);
            command.Parameters.Add(new SqlParameter("@RunningStatus", SqlDbType.TinyInt) { Value = RunningStatus });
            command.Parameters.Add(new SqlParameter("@ApprovalIntegratingStatus", SqlDbType.TinyInt) { Value = ApprovalIntegratingStatus });
            command.Parameters.Add(new SqlParameter("@RejectingStatus", SqlDbType.TinyInt) { Value = RejectingStatus });
            command.Parameters.Add(new SqlParameter("@CancelledStatus", SqlDbType.TinyInt) { Value = CancelledStatus });
            command.Parameters.Add(CreateLeaseOwnerParameter(leaseOwner));
            command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = fencingToken });
            command.Parameters.Add(new SqlParameter("@ReleaseLease", SqlDbType.Bit) { Value = releaseLease });
            command.Parameters.Add(new SqlParameter("@CancellationAcknowledgementValidated", SqlDbType.Bit)
            {
                Value = cancellationAcknowledgementValidated
            });

            AgentJobLeaseSaveResponse? response;
            await using (var reader = await command.ExecuteReaderAsync(
                             CommandBehavior.Default,
                             cancellationToken))
            {
                response = await ReadAgentJobLeaseSaveResponseAsync(reader, cancellationToken);
            }
            if (response is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            ValidateAgentJobLeaseSaveContext(
                response,
                snapshot,
                leaseOwner,
                fencingToken,
                releaseLease);
            await InsertNewEventsAsync(connection, transaction, snapshot, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    private static async Task NormalizeCancelledRunFinalizationSnapshotAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid jobId,
        string leaseOwner,
        long fencingToken,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

            /*
            Cancellation may be accepted after the Worker has persisted the recoverable
            run-finalization snapshot but before it writes the terminal Job projection. In that
            narrow window the durable Running payload can legitimately contain the Orchestrator's
            Cancelled result. Normalize only that exact, fenced finalization lineage before the
            cancellation receipt assertion; any unrelated result shape remains fail-closed.
            */
            UPDATE job WITH (UPDLOCK, ROWLOCK)
            SET Payload = JSON_MODIFY(job.Payload, N'$.result', NULL),
                UpdatedAt = @Now
            FROM agent.AgentJobs AS job
            WHERE job.JobId = @JobId
              AND job.Status = @RunningStatus
              AND job.CancellationRequested = 1
              AND job.LeaseOwner = @LeaseOwner
              AND job.FencingToken = @FencingToken
              AND job.LeaseExpiresAt > @Now
              AND ISJSON(job.Payload) = 1
              AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(job.Payload, N'$.jobId')) = @JobId
              AND JSON_VALUE(job.Payload, N'$.status') COLLATE Latin1_General_100_BIN2 = N'Running'
              AND JSON_VALUE(job.Payload, N'$.runStatus') COLLATE Latin1_General_100_BIN2 = N'Integrating'
              AND JSON_QUERY(job.Payload, N'$.waitState') IS NULL
              AND JSON_VALUE(job.Payload, N'$.completedAt') IS NULL
              AND JSON_QUERY(job.Payload, N'$.result') IS NOT NULL
              AND JSON_VALUE(job.Payload, N'$.result.status') COLLATE Latin1_General_100_BIN2 = N'Cancelled'
              AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(job.Payload, N'$.result.runId')) IS NOT NULL
              AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(job.Payload, N'$.result.runId')) <>
                  '00000000-0000-0000-0000-000000000000'
              AND TRY_CONVERT(bigint, JSON_VALUE(job.Payload, N'$.lastEventSequence')) IS NOT NULL
              AND 1 =
              (
                  SELECT COUNT_BIG(*)
                  FROM agent.AgentJobEvents AS finalizationEvent WITH (UPDLOCK, HOLDLOCK)
                  WHERE finalizationEvent.JobId = job.JobId
                    AND finalizationEvent.Sequence =
                        TRY_CONVERT(bigint, JSON_VALUE(job.Payload, N'$.lastEventSequence'))
                    AND ISJSON(finalizationEvent.Payload) = 1
                    AND TRY_CONVERT(bigint, JSON_VALUE(finalizationEvent.Payload, N'$.sequence')) =
                        finalizationEvent.Sequence
                    AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(finalizationEvent.Payload, N'$.jobId')) = job.JobId
                    AND JSON_VALUE(finalizationEvent.Payload, N'$.progress.status')
                        COLLATE Latin1_General_100_BIN2 = N'Integrating'
                    AND JSON_VALUE(finalizationEvent.Payload, N'$.progress.eventType')
                        COLLATE Latin1_General_100_BIN2 IN
                        (N'job.run-finalization-started', N'job.run-finalization-recovery-scheduled')
                    AND TRY_CONVERT(uniqueidentifier, JSON_VALUE(finalizationEvent.Payload, N'$.progress.runId')) =
                        TRY_CONVERT(uniqueidentifier, JSON_VALUE(job.Payload, N'$.result.runId'))
              );
            """;
        AddJobId(command, jobId);
        command.Parameters.Add(new SqlParameter("@RunningStatus", SqlDbType.TinyInt) { Value = RunningStatus });
        command.Parameters.Add(CreateLeaseOwnerParameter(leaseOwner));
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = fencingToken });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> AssertCancellationAcknowledgementAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid jobId,
        string leaseOwner,
        long fencingToken,
        AgentJobEvent terminalEvent,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.AssertAgentJobCancellationAcknowledgement";
        AddJobId(command, jobId);
        command.Parameters.Add(CreateLeaseOwnerParameter(leaseOwner));
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = fencingToken });
        command.Parameters.Add(new SqlParameter("@TerminalEventSequence", SqlDbType.BigInt)
        {
            Value = terminalEvent.Sequence
        });
        command.Parameters.Add(new SqlParameter("@TerminalEventCreatedAt", SqlDbType.DateTimeOffset)
        {
            Scale = 7,
            Value = terminalEvent.Progress.Timestamp
        });

        await using var reader = await command.ExecuteReaderAsync(
            CommandBehavior.Default,
            cancellationToken);
        return await ReadCancellationAcknowledgementAsync(reader, cancellationToken);
    }

    public Task<AgentCommandApprovalSuspensionResult> SuspendForCommandApprovalAsync(
        AgentJobSnapshot snapshot,
        AgentJournalExecutionLease lease,
        AgentCommandApprovalSuspension request,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        return SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.AgentJobStore,
            retryCancellationToken => SuspendForCommandApprovalOnceAsync(
                snapshot,
                lease,
                request,
                retryCancellationToken),
            cancellationToken);
    }

    private async Task<AgentCommandApprovalSuspensionResult> SuspendForCommandApprovalOnceAsync(
        AgentJobSnapshot snapshot,
        AgentJournalExecutionLease lease,
        AgentCommandApprovalSuspension request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(request);
        ValidateSnapshot(snapshot);
        ValidateLeaseOwner(lease.LeaseOwner);

        if (snapshot.Job.JobId != lease.JobId)
            throw new ArgumentException("The approval wait snapshot does not match the journal lease job.", nameof(snapshot));
        if (snapshot.Job.Status != AgentJobStatus.AwaitingApproval ||
            snapshot.Job.RunStatus != AgentRunStatus.AwaitingApproval ||
            snapshot.Job.WaitState?.Kind != AgentJobWaitKind.CommandExecution ||
            snapshot.Job.IsTerminal)
        {
            throw new ArgumentException(
                "A command approval suspension snapshot must be a non-terminal CommandExecution wait.",
                nameof(snapshot));
        }
        if (lease.FencingToken <= 0)
            throw new ArgumentOutOfRangeException(nameof(lease), "The approval suspension requires a positive fencing token.");

        var durationSeconds = request.ApprovalDuration.TotalSeconds;
        if (!double.IsFinite(durationSeconds) || durationSeconds > 604_800)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "Command approval duration must not exceed seven days.");
        }
        var approvalDurationSeconds = checked((int)Math.Ceiling(durationSeconds));
        if (approvalDurationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "Command approval duration must be positive.");

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        try
        {
            AgentCommandApprovalSuspensionResult result;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandType = CommandType.StoredProcedure;
                command.CommandText = "agent.SuspendAgentJobForCommandApproval";
                AddJobId(command, snapshot.Job.JobId);
                command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt)
                {
                    Value = (int)snapshot.Job.Status
                });
                command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1)
                {
                    Value = SerializeJobPayload(snapshot.Job)
                });
                command.Parameters.Add(new SqlParameter("@CancellationRequested", SqlDbType.Bit)
                {
                    Value = snapshot.Job.CancellationRequested
                });
                AddJournalLeaseParameters(command, lease);
                AddCommandApprovalSuspensionParameters(
                    command,
                    request,
                    approvalDurationSeconds);

                try
                {
                    await using var reader = await command.ExecuteReaderAsync(
                        CommandBehavior.Default,
                        cancellationToken);
                    result = await ReadCommandApprovalSuspensionResultAsync(
                        reader,
                        cancellationToken);
                }
                catch (SqlException exception) when (exception.Number == 51261)
                {
                    throw new AgentJobLeaseLostException(lease.JobId, lease.FencingToken);
                }
            }

            if (result.ApprovalId != request.ApprovalId || result.OperationId != request.OperationId)
                throw new InvalidOperationException("Command approval suspension returned a mismatched identity.");

            await InsertNewEventsAsync(connection, transaction, snapshot, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    public async Task<bool> RequestCancellationAsync(Guid jobId, CancellationToken cancellationToken) =>
        (await RequestCancellationAsync(
            jobId,
            AgentResourceOwner.LocalDevelopment,
            idempotency: null,
            cancellationToken)).WasAccepted;

    public Task<AgentJobCancellationResult> RequestCancellationAsync(
        Guid jobId,
        AgentJobCancellationIdempotency? idempotency,
        CancellationToken cancellationToken) =>
        RequestCancellationAsync(
            jobId,
            AgentResourceOwner.LocalDevelopment,
            idempotency,
            cancellationToken);

    public Task<AgentJobCancellationResult> RequestCancellationAsync(
        Guid jobId,
        AgentResourceOwner owner,
        AgentJobCancellationIdempotency? idempotency,
        CancellationToken cancellationToken)
    {
        EnsureWritable();
        if (jobId == Guid.Empty)
            throw new ArgumentException("Agent job cancellation requires a non-empty job identifier.", nameof(jobId));
        ArgumentNullException.ThrowIfNull(owner);
        ValidateCancellationIdempotency(idempotency);

        return SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.AgentJobStore,
            retryCancellationToken => RequestCancellationOnceAsync(
                jobId,
                owner,
                idempotency,
                retryCancellationToken),
            cancellationToken);
    }

    private async Task<AgentJobCancellationResult> RequestCancellationOnceAsync(
        Guid jobId,
        AgentResourceOwner owner,
        AgentJobCancellationIdempotency? idempotency,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        // The procedure owns an inner transaction, but only this outer transaction can keep its mutation
        // uncommitted until the complete named/typed response protocol has been validated by the caller.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            AgentJobCancellationResult result;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandType = CommandType.StoredProcedure;
                command.CommandText = "agent.RequestAgentJobCancellation";
                AddJobId(command, jobId);
                AddOwner(command, owner);
                command.Parameters.Add(new SqlParameter("@IdempotencyKeySha256", SqlDbType.Char, 64)
                {
                    Value = idempotency is null ? DBNull.Value : idempotency.KeyHash
                });
                command.Parameters.Add(new SqlParameter("@RequestSha256", SqlDbType.Char, 64)
                {
                    Value = idempotency is null ? DBNull.Value : idempotency.RequestHash
                });

                try
                {
                    await using var reader = await command.ExecuteReaderAsync(
                        CommandBehavior.Default,
                        cancellationToken);
                    result = await ReadAgentJobCancellationResultAsync(reader, cancellationToken);
                }
                catch (SqlException exception) when (exception.Number == 51278)
                {
                    throw new AgentJobCancellationConflictException(jobId, exception);
                }
                catch (SqlException exception) when (exception.Number == 51280)
                {
                    throw new AgentJobCancellationIdempotencyConflictException(jobId, exception);
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            await TryRollbackAsync(transaction);
            throw;
        }
    }

    internal static Task<DbDataReader> ExecutePayloadReaderAsync(
        DbCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
    }

    internal static async Task<AgentJobLeaseClaimResponse?> ReadAgentJobLeaseClaimResponseAsync(
        DbDataReader reader,
        CancellationToken cancellationToken,
        int maximumPayloadUtf8Bytes = AgentJobOptions.DefaultMaxJobPayloadUtf8Bytes)
    {
        const string responseName = "agent job lease claim";
        ArgumentNullException.ThrowIfNull(reader);
        ValidateSqlResponseColumns(
            reader,
            responseName,
            ("JobId", typeof(Guid)),
            ("TenantIdSha256", typeof(string)),
            ("PrincipalIdSha256", typeof(string)),
            ("Status", typeof(byte)),
            ("Payload", typeof(string)),
            ("LeaseOwner", typeof(string)),
            ("PreviousFencingToken", typeof(long)),
            ("FencingToken", typeof(long)),
            ("LeaseIssuedAt", typeof(DateTimeOffset)),
            ("LeaseExpiresAt", typeof(DateTimeOffset)),
            ("CancellationRequested", typeof(bool)),
            ("ParentJobId", typeof(Guid)),
            ("DecisionIdempotencyKeyHash", typeof(string)),
            ("DecisionIdempotencyRequestHash", typeof(string)));

        if (!await reader.ReadAsync(cancellationToken))
        {
            if (await reader.NextResultAsync(cancellationToken))
                throw InvalidSqlResponse(responseName, "received an unexpected additional result set.");
            return null;
        }

        // SequentialAccess requires consuming each value before advancing its ordinal.
        EnsureSqlResponseValue(reader, responseName, 0);
        var jobId = reader.GetGuid(0);
        AgentResourceOwner owner;
        try
        {
            EnsureSqlResponseValue(reader, responseName, 1);
            var tenantHash = reader.GetString(1);
            EnsureSqlResponseValue(reader, responseName, 2);
            var principalHash = reader.GetString(2);
            owner = new AgentResourceOwner(tenantHash, principalHash);
        }
        catch (ArgumentException exception)
        {
            throw InvalidSqlResponse(
                responseName,
                $"resource owner hashes must be canonical lowercase SHA-256 values: {exception.Message}");
        }

        EnsureSqlResponseValue(reader, responseName, 3);
        var statusValue = reader.GetByte(3);
        EnsureSqlResponseValue(reader, responseName, 4);
        string payload;
        try
        {
            using var textReader = reader.GetTextReader(4);
            payload = await SqlAgentJobPayloadCodec.ReadAsync(textReader, maximumPayloadUtf8Bytes, cancellationToken);
        }
        catch (JsonException)
        {
            throw InvalidSqlResponse(responseName, "Payload exceeds its UTF-8 byte limit or contains invalid text.");
        }
        EnsureSqlResponseValue(reader, responseName, 5);
        var leaseOwner = reader.GetString(5);
        EnsureSqlResponseValue(reader, responseName, 6);
        var previousFencingToken = reader.GetInt64(6);
        EnsureSqlResponseValue(reader, responseName, 7);
        var fencingToken = reader.GetInt64(7);
        EnsureSqlResponseValue(reader, responseName, 8);
        var leaseIssuedAt = reader.GetFieldValue<DateTimeOffset>(8);
        EnsureSqlResponseValue(reader, responseName, 9);
        var leaseExpiresAt = reader.GetFieldValue<DateTimeOffset>(9);
        EnsureSqlResponseValue(reader, responseName, 10);
        var cancellationRequested = reader.GetBoolean(10);
        var parentJobId = reader.IsDBNull(11) ? null : (Guid?)reader.GetGuid(11);
        var decisionKeyHash = reader.IsDBNull(12) ? null : reader.GetString(12);
        var decisionRequestHash = reader.IsDBNull(13) ? null : reader.GetString(13);
        await EnsureSqlResponseCompleteAsync(reader, responseName, cancellationToken);

        if (jobId == Guid.Empty)
            throw InvalidSqlResponse(responseName, "JobId must not be empty.");
        if (!Enum.IsDefined(typeof(AgentJobStatus), (int)statusValue) ||
            !IsLeaseExecutionStatus((AgentJobStatus)statusValue))
        {
            throw InvalidSqlResponse(
                responseName,
                $"Status value {statusValue} is not a supported lease execution state.");
        }
        if (string.IsNullOrWhiteSpace(payload))
            throw InvalidSqlResponse(responseName, "Payload must not be empty.");
        if (string.IsNullOrWhiteSpace(leaseOwner) || leaseOwner.Length > MaximumLeaseOwnerLength)
        {
            throw InvalidSqlResponse(
                responseName,
                $"LeaseOwner must contain between 1 and {MaximumLeaseOwnerLength} characters.");
        }
        if (previousFencingToken < 0 ||
            previousFencingToken == long.MaxValue ||
            fencingToken != previousFencingToken + 1)
        {
            throw InvalidSqlResponse(
                responseName,
                "FencingToken must be the exact positive successor of PreviousFencingToken.");
        }
        if (leaseExpiresAt <= leaseIssuedAt)
            throw InvalidSqlResponse(responseName, "LeaseExpiresAt must be later than LeaseIssuedAt.");
        if (parentJobId == Guid.Empty)
            throw InvalidSqlResponse(responseName, "ParentJobId must not be empty when present.");

        AgentJobDecisionIdempotency? decisionIdempotency = null;
        if (decisionKeyHash is null ^ decisionRequestHash is null)
        {
            throw InvalidSqlResponse(
                responseName,
                "decision idempotency key and request hashes must both be null or both be present.");
        }
        if (decisionKeyHash is not null)
        {
            if (!IsSha256Hex(decisionKeyHash) || !IsSha256Hex(decisionRequestHash!))
            {
                throw InvalidSqlResponse(
                    responseName,
                    "decision idempotency metadata must contain canonical lowercase SHA-256 hashes.");
            }
            decisionIdempotency = new AgentJobDecisionIdempotency(decisionKeyHash, decisionRequestHash!);
        }

        return new AgentJobLeaseClaimResponse(
            jobId,
            owner,
            (AgentJobStatus)statusValue,
            payload,
            leaseOwner,
            previousFencingToken,
            fencingToken,
            leaseIssuedAt,
            leaseExpiresAt,
            cancellationRequested,
            parentJobId,
            decisionIdempotency);
    }

    internal static async Task<AgentJobLeaseRenewalResponse?> ReadAgentJobLeaseRenewalResponseAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        const string responseName = "agent job lease renewal";
        ArgumentNullException.ThrowIfNull(reader);
        ValidateSqlResponseColumns(
            reader,
            responseName,
            ("JobId", typeof(Guid)),
            ("Status", typeof(byte)),
            ("LeaseOwner", typeof(string)),
            ("FencingToken", typeof(long)),
            ("LeaseRenewedAt", typeof(DateTimeOffset)),
            ("LeaseExpiresAt", typeof(DateTimeOffset)),
            ("CancellationRequested", typeof(bool)));

        if (!await reader.ReadAsync(cancellationToken))
        {
            if (await reader.NextResultAsync(cancellationToken))
                throw InvalidSqlResponse(responseName, "received an unexpected additional result set.");
            return null;
        }

        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
            EnsureSqlResponseValue(reader, responseName, ordinal);
        var jobId = reader.GetGuid(0);
        var statusValue = reader.GetByte(1);
        var leaseOwner = reader.GetString(2);
        var fencingToken = reader.GetInt64(3);
        var leaseRenewedAt = reader.GetFieldValue<DateTimeOffset>(4);
        var leaseExpiresAt = reader.GetFieldValue<DateTimeOffset>(5);
        var cancellationRequested = reader.GetBoolean(6);
        await EnsureSqlResponseCompleteAsync(reader, responseName, cancellationToken);

        if (jobId == Guid.Empty)
            throw InvalidSqlResponse(responseName, "JobId must not be empty.");
        if (!Enum.IsDefined(typeof(AgentJobStatus), (int)statusValue) ||
            !IsLeaseExecutionStatus((AgentJobStatus)statusValue))
        {
            throw InvalidSqlResponse(
                responseName,
                $"Status value {statusValue} is not a supported lease execution state.");
        }
        if (string.IsNullOrWhiteSpace(leaseOwner) || leaseOwner.Length > MaximumLeaseOwnerLength)
        {
            throw InvalidSqlResponse(
                responseName,
                $"LeaseOwner must contain between 1 and {MaximumLeaseOwnerLength} characters.");
        }
        if (fencingToken <= 0)
            throw InvalidSqlResponse(responseName, "FencingToken must be positive.");
        if (leaseExpiresAt <= leaseRenewedAt)
            throw InvalidSqlResponse(responseName, "LeaseExpiresAt must be later than LeaseRenewedAt.");

        return new AgentJobLeaseRenewalResponse(
            jobId,
            (AgentJobStatus)statusValue,
            leaseOwner,
            fencingToken,
            leaseRenewedAt,
            leaseExpiresAt,
            cancellationRequested);
    }

    internal static async Task<AgentJobLeaseSaveResponse?> ReadAgentJobLeaseSaveResponseAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        const string responseName = "agent job leased save";
        ArgumentNullException.ThrowIfNull(reader);
        ValidateSqlResponseColumns(
            reader,
            responseName,
            ("JobId", typeof(Guid)),
            ("Status", typeof(byte)),
            ("LeaseOwner", typeof(string)),
            ("FencingToken", typeof(long)),
            ("CancellationRequested", typeof(bool)),
            ("Saved", typeof(bool)));

        if (!await reader.ReadAsync(cancellationToken))
        {
            if (await reader.NextResultAsync(cancellationToken))
                throw InvalidSqlResponse(responseName, "received an unexpected additional result set.");
            return null;
        }

        EnsureSqlResponseValue(reader, responseName, 0);
        EnsureSqlResponseValue(reader, responseName, 1);
        EnsureSqlResponseValue(reader, responseName, 3);
        EnsureSqlResponseValue(reader, responseName, 4);
        EnsureSqlResponseValue(reader, responseName, 5);
        var jobId = reader.GetGuid(0);
        var statusValue = reader.GetByte(1);
        var leaseOwner = reader.IsDBNull(2) ? null : reader.GetString(2);
        var fencingToken = reader.GetInt64(3);
        var cancellationRequested = reader.GetBoolean(4);
        var saved = reader.GetBoolean(5);
        await EnsureSqlResponseCompleteAsync(reader, responseName, cancellationToken);

        if (jobId == Guid.Empty)
            throw InvalidSqlResponse(responseName, "JobId must not be empty.");
        if (!Enum.IsDefined(typeof(AgentJobStatus), (int)statusValue))
        {
            throw InvalidSqlResponse(
                responseName,
                $"Status value {statusValue} is outside the supported protocol range.");
        }
        if (leaseOwner is not null &&
            (string.IsNullOrWhiteSpace(leaseOwner) || leaseOwner.Length > MaximumLeaseOwnerLength))
        {
            throw InvalidSqlResponse(
                responseName,
                $"LeaseOwner must be null or contain between 1 and {MaximumLeaseOwnerLength} characters.");
        }
        if (fencingToken <= 0)
            throw InvalidSqlResponse(responseName, "FencingToken must be positive.");
        if (!saved)
            throw InvalidSqlResponse(responseName, "Saved must be true when a receipt row is returned.");

        return new AgentJobLeaseSaveResponse(
            jobId,
            (AgentJobStatus)statusValue,
            leaseOwner,
            fencingToken,
            cancellationRequested,
            saved);
    }

    internal static void ValidateAgentJobLeaseClaimContext(
        AgentJobLeaseClaimResponse response,
        string expectedLeaseOwner,
        Guid? expectedJobId,
        AgentResourceOwner? expectedOwner,
        int expectedLeaseDurationMilliseconds,
        params AgentJobStatus[] expectedStatuses)
    {
        const string responseName = "agent job lease claim";
        if (!response.LeaseOwner.Equals(expectedLeaseOwner, StringComparison.Ordinal))
        {
            throw InvalidSqlResponse(
                responseName,
                "LeaseOwner does not match the owner requested by this claim.");
        }
        if (expectedJobId is { } jobId && response.JobId != jobId)
        {
            throw InvalidSqlResponse(
                responseName,
                "JobId does not match the job requested by this claim.");
        }
        if (expectedOwner is not null && response.Owner != expectedOwner)
        {
            throw InvalidSqlResponse(
                responseName,
                "resource owner does not match the job requested by this claim.");
        }
        if (expectedStatuses.Length == 0 || !expectedStatuses.Contains(response.Status))
        {
            throw InvalidSqlResponse(
                responseName,
                $"Status {response.Status} is not valid for this claim boundary.");
        }
        if (response.LeaseExpiresAt - response.LeaseIssuedAt !=
            TimeSpan.FromMilliseconds(expectedLeaseDurationMilliseconds))
        {
            throw InvalidSqlResponse(
                responseName,
                "lease lifetime does not match the duration requested by this claim.");
        }
    }

    internal static void ValidateAgentJobLeaseRenewalContext(
        AgentJobLeaseRenewalResponse response,
        Guid expectedJobId,
        string expectedLeaseOwner,
        long expectedFencingToken,
        int expectedLeaseDurationMilliseconds)
    {
        const string responseName = "agent job lease renewal";
        if (response.JobId != expectedJobId)
            throw InvalidSqlResponse(responseName, "JobId does not match the renewed lease.");
        if (!response.LeaseOwner.Equals(expectedLeaseOwner, StringComparison.Ordinal))
            throw InvalidSqlResponse(responseName, "LeaseOwner does not match the renewed lease.");
        if (response.FencingToken != expectedFencingToken)
            throw InvalidSqlResponse(responseName, "FencingToken does not match the renewed lease.");
        if (response.LeaseExpiresAt - response.LeaseRenewedAt !=
            TimeSpan.FromMilliseconds(expectedLeaseDurationMilliseconds))
        {
            throw InvalidSqlResponse(
                responseName,
                "lease lifetime does not match the duration requested by this renewal.");
        }
    }

    internal static void ValidateAgentJobLeaseSaveContext(
        AgentJobLeaseSaveResponse response,
        AgentJobSnapshot snapshot,
        string expectedLeaseOwner,
        long expectedFencingToken,
        bool releaseLease)
    {
        const string responseName = "agent job leased save";
        if (response.JobId != snapshot.Job.JobId)
            throw InvalidSqlResponse(responseName, "JobId does not match the saved lease.");
        if (response.Status != snapshot.Job.Status)
            throw InvalidSqlResponse(responseName, "Status does not match the saved snapshot.");
        if (response.FencingToken != expectedFencingToken)
            throw InvalidSqlResponse(responseName, "FencingToken does not match the saved lease.");
        if (releaseLease)
        {
            if (response.LeaseOwner is not null)
                throw InvalidSqlResponse(responseName, "LeaseOwner must be null after lease release.");
        }
        else if (!string.Equals(response.LeaseOwner, expectedLeaseOwner, StringComparison.Ordinal))
        {
            throw InvalidSqlResponse(responseName, "LeaseOwner does not match the retained lease.");
        }
        if (snapshot.Job.CancellationRequested && !response.CancellationRequested)
        {
            throw InvalidSqlResponse(
                responseName,
                "CancellationRequested was lost while saving the leased snapshot.");
        }
    }

    private async Task<AgentJobLease> MaterializeClaimedLeaseAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJobLeaseClaimResponse response,
        CancellationToken cancellationToken)
    {
        var budget = new SqlAgentJobPayloadReadBudget(_maxReadPayloadUtf8Bytes);
        try
        {
            budget.Admit(response.Payload);
        }
        catch (JsonException)
        {
            throw InvalidSqlResponse("agent job lease claim", "Payload exceeds the read budget or contains invalid text.");
        }
        var job = DeserializeJob(
            response.JobId,
            response.Owner,
            (byte)response.Status,
            response.Payload,
            response.CancellationRequested,
            parentJobId: response.ParentJobId);
        var events = await LoadRecentEventsAsync(
            connection,
            transaction,
            response.JobId,
            _maxEventsPerJob,
            cancellationToken,
            budget);
        return new AgentJobLease(
            new AgentJobSnapshot(job, events.ToList())
            {
                Owner = response.Owner,
                DecisionIdempotency = response.DecisionIdempotency
            },
            response.LeaseOwner,
            response.FencingToken,
            response.LeaseExpiresAt,
            response.CancellationRequested);
    }

    internal static async Task<bool> ReadCancellationAcknowledgementAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        const string procedureName = "agent.AssertAgentJobCancellationAcknowledgement";
        ArgumentNullException.ThrowIfNull(reader);
        ValidateSqlResponseColumns(
            reader,
            procedureName,
            ("CanAcknowledge", typeof(bool)));

        if (!await reader.ReadAsync(cancellationToken))
            throw InvalidSqlResponse(procedureName, "expected exactly one row but received none.");
        EnsureSqlResponseValue(reader, procedureName, 0);
        var canAcknowledge = reader.GetBoolean(0);
        await EnsureSqlResponseCompleteAsync(reader, procedureName, cancellationToken);
        return canAcknowledge;
    }

    internal static async Task<AgentCommandApprovalSuspensionResult> ReadCommandApprovalSuspensionResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        const string procedureName = "agent.SuspendAgentJobForCommandApproval";
        ArgumentNullException.ThrowIfNull(reader);
        ValidateSqlResponseColumns(
            reader,
            procedureName,
            ("ApprovalId", typeof(Guid)),
            ("OperationId", typeof(Guid)),
            ("RequestedAt", typeof(DateTimeOffset)),
            ("ExpiresAt", typeof(DateTimeOffset)),
            ("IdempotentReplay", typeof(bool)));

        if (!await reader.ReadAsync(cancellationToken))
            throw InvalidSqlResponse(procedureName, "expected exactly one row but received none.");
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
            EnsureSqlResponseValue(reader, procedureName, ordinal);

        var result = new AgentCommandApprovalSuspensionResult(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetFieldValue<DateTimeOffset>(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetBoolean(4));
        await EnsureSqlResponseCompleteAsync(reader, procedureName, cancellationToken);

        if (result.ApprovalId == Guid.Empty)
            throw InvalidSqlResponse(procedureName, "ApprovalId must not be empty.");
        if (result.OperationId == Guid.Empty)
            throw InvalidSqlResponse(procedureName, "OperationId must not be empty.");
        if (result.ExpiresAt <= result.RequestedAt)
        {
            throw InvalidSqlResponse(
                procedureName,
                "ExpiresAt must be later than RequestedAt.");
        }

        return result;
    }

    internal static async Task<AgentJobCancellationResult> ReadAgentJobCancellationResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        const string procedureName = "agent.RequestAgentJobCancellation";
        ArgumentNullException.ThrowIfNull(reader);
        ValidateSqlResponseColumns(
            reader,
            procedureName,
            ("Accepted", typeof(bool)),
            ("Disposition", typeof(byte)),
            ("RequestId", typeof(Guid)),
            ("JobStatus", typeof(byte)),
            ("JobUpdatedAt", typeof(DateTimeOffset)));

        if (!await reader.ReadAsync(cancellationToken))
            throw InvalidSqlResponse(procedureName, "expected exactly one row but received none.");
        EnsureSqlResponseValue(reader, procedureName, 0);
        EnsureSqlResponseValue(reader, procedureName, 1);

        var accepted = reader.GetBoolean(0);
        var dispositionValue = reader.GetByte(1);
        Guid? requestId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
        var jobStatusValue = reader.IsDBNull(3) ? null : (byte?)reader.GetByte(3);
        DateTimeOffset? jobUpdatedAt = reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4);
        await EnsureSqlResponseCompleteAsync(reader, procedureName, cancellationToken);

        if (!Enum.IsDefined(typeof(AgentJobCancellationDisposition), (int)dispositionValue))
        {
            throw InvalidSqlResponse(
                procedureName,
                $"Disposition value {dispositionValue} is outside the supported protocol range.");
        }
        var disposition = (AgentJobCancellationDisposition)dispositionValue;

        AgentJobStatus? jobStatus = null;
        if (jobStatusValue is { } statusValue)
        {
            if (!Enum.IsDefined(typeof(AgentJobStatus), (int)statusValue))
            {
                throw InvalidSqlResponse(
                    procedureName,
                    $"JobStatus value {statusValue} is outside the supported protocol range.");
            }
            jobStatus = (AgentJobStatus)statusValue;
        }

        if (accepted != (disposition == AgentJobCancellationDisposition.Accepted))
        {
            throw InvalidSqlResponse(
                procedureName,
                "Accepted and Disposition are inconsistent.");
        }
        if (requestId == Guid.Empty)
            throw InvalidSqlResponse(procedureName, "RequestId must not be empty when present.");
        if (disposition == AgentJobCancellationDisposition.Accepted && requestId is null)
        {
            throw InvalidSqlResponse(
                procedureName,
                "Accepted cancellation must include its immutable RequestId.");
        }
        if (disposition == AgentJobCancellationDisposition.NotFound &&
            (requestId is not null || jobStatus is not null || jobUpdatedAt is not null))
        {
            throw InvalidSqlResponse(
                procedureName,
                "NotFound cancellation must not include durable job metadata.");
        }

        return new AgentJobCancellationResult(
            disposition,
            requestId,
            jobStatus,
            jobUpdatedAt);
    }

    private static void ValidateSqlResponseColumns(
        DbDataReader reader,
        string procedureName,
        params (string Name, Type ClrType)[] expectedColumns)
    {
        if (reader.FieldCount != expectedColumns.Length)
        {
            throw InvalidSqlResponse(
                procedureName,
                $"expected exactly {expectedColumns.Length} " +
                $"{(expectedColumns.Length == 1 ? "column" : "columns")} but received {reader.FieldCount}.");
        }

        for (var ordinal = 0; ordinal < expectedColumns.Length; ordinal++)
        {
            var expected = expectedColumns[ordinal];
            var actualName = reader.GetName(ordinal);
            if (!actualName.Equals(expected.Name, StringComparison.Ordinal))
            {
                throw InvalidSqlResponse(
                    procedureName,
                    $"expected column {ordinal} to be named {expected.Name} but received {actualName}.");
            }

            var actualType = reader.GetFieldType(ordinal);
            if (actualType != expected.ClrType)
            {
                throw InvalidSqlResponse(
                    procedureName,
                    $"expected {expected.Name} to use CLR type {expected.ClrType.Name} but received {actualType.Name}.");
            }
        }
    }

    private static void EnsureSqlResponseValue(
        DbDataReader reader,
        string procedureName,
        int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            throw InvalidSqlResponse(
                procedureName,
                $"{reader.GetName(ordinal)} must not be null.");
        }
    }

    private static async Task EnsureSqlResponseCompleteAsync(
        DbDataReader reader,
        string procedureName,
        CancellationToken cancellationToken)
    {
        if (await reader.ReadAsync(cancellationToken))
            throw InvalidSqlResponse(procedureName, "expected exactly one row but received more than one.");
        if (await reader.NextResultAsync(cancellationToken))
            throw InvalidSqlResponse(procedureName, "received an unexpected additional result set.");
    }

    private static InvalidDataException InvalidSqlResponse(string procedureName, string detail) =>
        new($"{procedureName} returned an invalid response: {detail}");

    private async Task ValidateSchemaAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var actualColumns = new Dictionary<string, ColumnSpecification>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT t.name, c.name, ty.name, c.max_length, c.scale, c.is_nullable, c.collation_name
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.columns AS c ON c.object_id = t.object_id
                INNER JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
                WHERE s.name = N'agent'
                  AND t.name IN (
                      N'AgentJobs', N'AgentJobDecisionIdempotencyLedger',
                      N'AgentJobEvents', N'AgentSubmissionAdmissionControl');
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var specification = new ColumnSpecification(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt16(3),
                    reader.GetByte(4),
                    reader.GetBoolean(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6));
                actualColumns[$"{specification.Table}.{specification.Column}"] = specification;
            }
        }

        var columnErrors = new List<string>();
        foreach (var expected in RequiredColumns)
        {
            if (!actualColumns.TryGetValue($"{expected.Table}.{expected.Column}", out var actual))
            {
                columnErrors.Add($"missing agent.{expected.Table}.{expected.Column}");
                continue;
            }

            if (!expected.Matches(actual))
                columnErrors.Add(
                    $"agent.{expected.Table}.{expected.Column} expected {expected.Description}, actual {actual.Description}");
        }

        var actualObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT N'INDEX', t.name, i.name
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name IN (
                      N'AgentJobs', N'AgentJobDecisionIdempotencyLedger',
                      N'AgentJobEvents', N'AgentSubmissionAdmissionControl')
                  AND i.name IS NOT NULL
                UNION ALL
                SELECT N'FOREIGN_KEY', t.name, fk.name
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.foreign_keys AS fk ON fk.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name IN (N'AgentJobs', N'AgentJobDecisionIdempotencyLedger', N'AgentJobEvents')
                UNION ALL
                SELECT N'CHECK_CONSTRAINT', t.name, cc.name
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name IN (
                      N'AgentJobs', N'AgentJobDecisionIdempotencyLedger',
                      N'AgentJobEvents', N'AgentSubmissionAdmissionControl');
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                actualObjects.Add($"{reader.GetString(0)}:{reader.GetString(1)}:{reader.GetString(2)}");
        }

        var missingObjects = RequiredDatabaseObjects.Where(required => !actualObjects.Contains(required)).ToArray();
        // Definition validation includes data queries that require the reviewed column contract.
        // Preserve the metadata rejection below instead of querying an incompatible table.
        IReadOnlyList<string> definitionErrors = columnErrors.Count == 0
            ? await ValidateDatabaseObjectDefinitionsAsync(connection, cancellationToken)
            : [];
        if (columnErrors.Count == 0 && missingObjects.Length == 0 && definitionErrors.Count == 0) return;

        var details = columnErrors
            .Concat(missingObjects.Select(item => $"missing {item}"))
            .Concat(definitionErrors)
            .ToArray();
        throw new InvalidOperationException(
            "SQL Server agent job schema is incompatible. Apply docs/sql-server-schema.sql before startup. " +
            string.Join("; ", details));
    }

    private static async Task<IReadOnlyList<string>> ValidateDatabaseObjectDefinitionsAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var indexColumns = new List<(string Column, int KeyOrdinal, bool IsIncluded)>();
        bool? isUnique = null;
        bool? hasFilter = null;
        bool? isIndexDisabled = null;
        bool? ignoreDuplicateKey = null;
        string? filterDefinition = null;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT i.is_unique, i.has_filter, i.filter_definition, i.is_disabled, i.ignore_dup_key,
                       c.name, ic.key_ordinal, ic.is_included_column
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
                INNER JOIN sys.index_columns AS ic
                    ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                INNER JOIN sys.columns AS c
                    ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND i.name = N'UX_AgentJobs_IdempotencyKeyHash'
                ORDER BY ic.index_column_id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                isUnique ??= reader.GetBoolean(0);
                hasFilter ??= reader.GetBoolean(1);
                filterDefinition ??= reader.IsDBNull(2) ? null : reader.GetString(2);
                isIndexDisabled ??= reader.GetBoolean(3);
                ignoreDuplicateKey ??= reader.GetBoolean(4);
                indexColumns.Add((reader.GetString(5), reader.GetByte(6), reader.GetBoolean(7)));
            }
        }

        if (isUnique is not null)
        {
            if (isUnique != true)
                errors.Add("INDEX:AgentJobs:UX_AgentJobs_IdempotencyKeyHash must be unique");
            if (hasFilter != true ||
                SqlServerDefinitionNormalizer.Normalize(filterDefinition) != "(IDEMPOTENCYKEYHASHISNOTNULL)")
                errors.Add(
                    "INDEX:AgentJobs:UX_AgentJobs_IdempotencyKeyHash must filter on IdempotencyKeyHash IS NOT NULL");
            if (isIndexDisabled == true)
                errors.Add("INDEX:AgentJobs:UX_AgentJobs_IdempotencyKeyHash must be enabled");
            if (ignoreDuplicateKey == true)
                errors.Add("INDEX:AgentJobs:UX_AgentJobs_IdempotencyKeyHash must use IGNORE_DUP_KEY = OFF");

            var keyColumns = indexColumns
                .Where(item => !item.IsIncluded)
                .OrderBy(item => item.KeyOrdinal)
                .Select(item => item.Column)
                .ToArray();
            if (keyColumns.Length != 1 ||
                !keyColumns[0].Equals("IdempotencyKeyHash", StringComparison.OrdinalIgnoreCase))
                errors.Add(
                    "INDEX:AgentJobs:UX_AgentJobs_IdempotencyKeyHash must use IdempotencyKeyHash as its only key column");

            var includedColumns = indexColumns
                .Where(item => item.IsIncluded)
                .Select(item => item.Column)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!includedColumns.Contains("IdempotencyRequestHash") || !includedColumns.Contains("JobId"))
                errors.Add(
                    "INDEX:AgentJobs:UX_AgentJobs_IdempotencyKeyHash must include IdempotencyRequestHash and JobId");
        }

        bool? isConstraintDisabled = null;
        bool? isConstraintUntrusted = null;
        bool? isConstraintNotForReplication = null;
        string? constraintDefinition = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND cc.name = N'CK_AgentJobs_IdempotencyPair';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                isConstraintDisabled = reader.GetBoolean(0);
                isConstraintUntrusted = reader.GetBoolean(1);
                constraintDefinition = reader.GetString(2);
                isConstraintNotForReplication = reader.GetBoolean(3);
            }
        }

        if (isConstraintDisabled is not null)
        {
            if (isConstraintDisabled == true)
                errors.Add("CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_IdempotencyPair must be enabled");
            if (isConstraintUntrusted == true)
                errors.Add("CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_IdempotencyPair must be trusted");
            if (isConstraintNotForReplication == true)
                errors.Add("CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_IdempotencyPair must apply during replication");

            const string expectedConstraint =
                "(IDEMPOTENCYKEYHASHISNULLANDIDEMPOTENCYREQUESTHASHISNULLOR" +
                "IDEMPOTENCYKEYHASHISNOTNULLANDIDEMPOTENCYREQUESTHASHISNOTNULL)";
            if (SqlServerDefinitionNormalizer.Normalize(constraintDefinition) != expectedConstraint)
                errors.Add(
                    "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_IdempotencyPair has an incompatible definition" +
                    SqlServerCheckDefinitionDiagnostic.Describe(expectedConstraint, SqlServerDefinitionNormalizer.Normalize(constraintDefinition)));
        }

        await ValidateDecisionIdempotencyIndexAsync(connection, errors, cancellationToken);
        await ValidateDecisionIdempotencyConstraintAsync(connection, errors, cancellationToken);
        await ValidateDecisionSubmissionProcedureAsync(connection, errors, cancellationToken);
        await ValidateResourceOwnerConstraintAsync(connection, errors, cancellationToken);
        await ValidateOwnerJobIndexAsync(connection, errors, cancellationToken);
        await ValidateParentOwnerForeignKeyAsync(connection, errors, cancellationToken);
        await ValidateRetrySuccessorIndexAsync(connection, errors, cancellationToken);
        await ValidateRetryParentForeignKeyAsync(connection, errors, cancellationToken);
        await ValidateRetryLineageConstraintAsync(connection, errors, cancellationToken);
        await ValidateRetryLineageTopologyAsync(connection, errors, cancellationToken);
        await ValidateDeploymentRouteConstraintAsync(connection, errors, cancellationToken);
        await ValidateNextAttemptConstraintAsync(connection, errors, cancellationToken);
        await ValidateClaimIndexAsync(
            connection,
            "IX_AgentJobs_Claim",
            [
                "DeploymentRouteSchemaVersion",
                "DeploymentRouteSha256",
                "Status",
                "NextAttemptAt",
                "LeaseExpiresAt",
                "CreatedAt",
                "JobId"
            ],
            errors,
            cancellationToken);
        await ValidateClaimIndexAsync(
            connection,
            "IX_AgentJobs_DecisionClaim",
            [
                "DeploymentRouteSchemaVersion",
                "DeploymentRouteSha256",
                "Status",
                "LeaseExpiresAt",
                "UpdatedAt",
                "JobId"
            ],
            errors,
            cancellationToken);

        return errors;
    }

    private static async Task ValidateDecisionIdempotencyIndexAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        const string objectName = "INDEX:AgentJobs:UX_AgentJobs_DecisionIdempotencyKeyHash";
        var columns = new List<(string Column, int KeyOrdinal, bool Descending, bool Included)>();
        bool? unique = null;
        bool? hasFilter = null;
        bool? disabled = null;
        bool? ignoreDuplicateKey = null;
        string? filterDefinition = null;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT i.is_unique, i.has_filter, i.filter_definition, i.is_disabled, i.ignore_dup_key,
                       c.name, ic.key_ordinal, ic.is_descending_key, ic.is_included_column
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
                INNER JOIN sys.index_columns AS ic
                    ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                INNER JOIN sys.columns AS c
                    ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND i.name = N'UX_AgentJobs_DecisionIdempotencyKeyHash'
                ORDER BY ic.key_ordinal, ic.index_column_id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                unique ??= reader.GetBoolean(0);
                hasFilter ??= reader.GetBoolean(1);
                filterDefinition ??= reader.IsDBNull(2) ? null : reader.GetString(2);
                disabled ??= reader.GetBoolean(3);
                ignoreDuplicateKey ??= reader.GetBoolean(4);
                columns.Add((reader.GetString(5), reader.GetByte(6), reader.GetBoolean(7), reader.GetBoolean(8)));
            }
        }

        if (unique is null) return;
        if (unique != true)
            errors.Add($"{objectName} must be unique");
        if (disabled == true)
            errors.Add($"{objectName} must be enabled");
        if (ignoreDuplicateKey == true)
            errors.Add($"{objectName} must use IGNORE_DUP_KEY = OFF");
        if (hasFilter != true ||
            SqlServerDefinitionNormalizer.Normalize(filterDefinition) !=
            "(DECISIONIDEMPOTENCYKEYHASHISNOTNULL)")
        {
            errors.Add($"{objectName} must filter exactly on DecisionIdempotencyKeyHash IS NOT NULL");
        }

        var keyColumns = columns
            .Where(column => !column.Included)
            .OrderBy(column => column.KeyOrdinal)
            .ToArray();
        if (keyColumns.Length != 1 ||
            !keyColumns[0].Column.Equals("DecisionIdempotencyKeyHash", StringComparison.OrdinalIgnoreCase) ||
            keyColumns[0].KeyOrdinal != 1 ||
            keyColumns[0].Descending)
        {
            errors.Add($"{objectName} must use ascending DecisionIdempotencyKeyHash as its only key column");
        }

        var includedColumns = columns
            .Where(column => column.Included)
            .Select(column => column.Column)
            .OrderBy(column => column, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var expectedIncludedColumns = new[]
        {
            "DecisionIdempotencyRequestHash",
            "JobId",
            "PrincipalIdSha256",
            "TenantIdSha256"
        }.OrderBy(column => column, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!includedColumns.SequenceEqual(expectedIncludedColumns, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add(
                $"{objectName} must include exactly DecisionIdempotencyRequestHash, JobId, " +
                "TenantIdSha256, and PrincipalIdSha256");
        }
    }

    private static async Task ValidateDecisionIdempotencyConstraintAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        const string objectName = "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_DecisionIdempotencyPair";
        bool? disabled = null;
        bool? untrusted = null;
        bool? notForReplication = null;
        string? definition = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT cc.is_disabled, cc.is_not_trusted, cc.is_not_for_replication, cc.definition
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND cc.name = N'CK_AgentJobs_DecisionIdempotencyPair';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                disabled = reader.GetBoolean(0);
                untrusted = reader.GetBoolean(1);
                notForReplication = reader.GetBoolean(2);
                definition = reader.GetString(3);
            }
        }

        if (disabled is null) return;
        if (disabled == true)
            errors.Add($"{objectName} must be enabled");
        if (untrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (notForReplication == true)
            errors.Add($"{objectName} must apply during replication");

        const string expectedDefinition =
            "(DECISIONIDEMPOTENCYKEYHASHISNULLANDDECISIONIDEMPOTENCYREQUESTHASHISNULLOR" +
            "DECISIONIDEMPOTENCYKEYHASHISNOTNULLANDDECISIONIDEMPOTENCYREQUESTHASHISNOTNULLAND" +
            "LEN(DECISIONIDEMPOTENCYKEYHASH)=(64)AND" +
            "NOTDECISIONIDEMPOTENCYKEYHASHLIKE('%[^0-9a-f]%')COLLATELATIN1_GENERAL_100_BIN2AND" +
            "LEN(DECISIONIDEMPOTENCYREQUESTHASH)=(64)AND" +
            "NOTDECISIONIDEMPOTENCYREQUESTHASHLIKE('%[^0-9a-f]%')COLLATELATIN1_GENERAL_100_BIN2)";
        if (SqlServerDefinitionNormalizer.Normalize(definition) != expectedDefinition)
            errors.Add($"{objectName} has an incompatible definition" +
                SqlServerCheckDefinitionDiagnostic.Describe(expectedDefinition, SqlServerDefinitionNormalizer.Normalize(definition)));
    }

    private static async Task ValidateDecisionSubmissionProcedureAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        const string objectName = "PROCEDURE:agent.SubmitAgentJobDecision";
        string? definition = null;
        int? executeAsPrincipalId = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT module.definition, module.execute_as_principal_id
                FROM sys.schemas AS s
                INNER JOIN sys.procedures AS procedureObject ON procedureObject.schema_id = s.schema_id
                LEFT JOIN sys.sql_modules AS module ON module.object_id = procedureObject.object_id
                WHERE s.name = N'agent'
                  AND procedureObject.name = N'SubmitAgentJobDecision';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                definition = reader.IsDBNull(0) ? null : reader.GetString(0);
                executeAsPrincipalId = reader.IsDBNull(1) ? null : reader.GetInt32(1);
            }
            else
            {
                errors.Add($"missing {objectName}");
                return;
            }
        }

        if (executeAsPrincipalId is not null)
            errors.Add($"{objectName} must execute as CALLER");
        if (string.IsNullOrWhiteSpace(definition))
        {
            errors.Add($"{objectName} definition is unavailable");
            return;
        }

        var normalized = SqlServerDefinitionNormalizer.Normalize(definition);
        string[] requiredFragments =
        [
            "@DecisionIdempotencyKeyHash char(64)",
            "@DecisionIdempotencyRequestHash char(64)",
            "@DecisionRetryGeneration int = NULL",
            "@DecisionOperationId uniqueidentifier = NULL",
            "SET XACT_ABORT ON",
            "BEGIN TRANSACTION",
            "FROM agent.AgentJobDecisionIdempotencyLedger WITH " +
                "(UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobDecisionIdempotencyLedger))",
            "WHERE DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash",
            "@ExistingTenantIdSha256 = @TenantIdSha256",
            "@ExistingPrincipalIdSha256 = @PrincipalIdSha256",
            "@ExistingRequestHash = @DecisionIdempotencyRequestHash",
            "FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)",
            "AND TenantIdSha256 = @TenantIdSha256",
            "AND PrincipalIdSha256 = @PrincipalIdSha256",
            "@CurrentStatus <> @AwaitingApprovalStatus",
            "FROM agent.AgentJobDecisionIdempotencyLedger WITH " +
                "(UPDLOCK, HOLDLOCK, INDEX(UX_AgentJobDecisionIdempotencyLedger_JobGeneration))",
            "FROM OPENJSON(@CurrentPayload, N'$.result.approval.decisionIdempotencyHistory')",
            "@LedgerCount <> @LatestRetryGeneration + 1",
            "@LatestDecisionOperationId IS NULL",
            "@Status NOT IN (@ApprovalIntegratingStatus, @RejectingStatus)",
            "@DecisionRetryGeneration <> @LedgerCount",
            "FROM OPENJSON(@Payload, N'$.result.approval.decisionIdempotencyHistory')",
            "WHERE RetryGeneration = @DecisionRetryGeneration",
            "AND DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash",
            "AND DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash",
            "AND DecisionOperationId = @DecisionOperationId",
            "UPDATE agent.AgentJobs",
            "DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash",
            "DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash",
            "AND Status = @AwaitingApprovalStatus",
            "@LedgerCount = 0 AND",
            "@LedgerCount > 0 AND",
            "IF @@ROWCOUNT <> 1",
            "INSERT INTO agent.AgentJobDecisionIdempotencyLedger",
            "DecisionIdempotencyRequestHash, RetryGeneration, DecisionOperationId, CreatedAt",
            "@DecisionIdempotencyRequestHash, @DecisionRetryGeneration, @DecisionOperationId, @Now",
            "ROLLBACK TRANSACTION"
        ];
        foreach (var fragment in requiredFragments)
        {
            if (!normalized.Contains(SqlServerDefinitionNormalizer.Normalize(fragment), StringComparison.Ordinal))
                errors.Add($"{objectName} definition is missing required fragment: {fragment}");
        }

        if (normalized.Contains("EXECUTEAS", StringComparison.Ordinal))
            errors.Add($"{objectName} must not use EXECUTE AS");
        if (normalized.Contains("EXEC(", StringComparison.Ordinal) ||
            normalized.Contains("SP_EXECUTESQL", StringComparison.Ordinal))
        {
            errors.Add($"{objectName} must not use dynamic SQL");
        }
    }

    private static async Task ValidateResourceOwnerConstraintAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        bool? isDisabled = null;
        bool? isUntrusted = null;
        bool? isNotForReplication = null;
        string? definition = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND cc.name = N'CK_AgentJobs_ResourceOwner';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                isDisabled = reader.GetBoolean(0);
                isUntrusted = reader.GetBoolean(1);
                definition = reader.GetString(2);
                isNotForReplication = reader.GetBoolean(3);
            }
        }

        if (isDisabled is null) return;
        const string objectName = "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_ResourceOwner";
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");
        if (isUntrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (isNotForReplication == true)
            errors.Add($"{objectName} must apply during replication");

        const string expectedConstraint =
            "(LEN(TENANTIDSHA256)=(64)ANDNOTTENANTIDSHA256LIKE'%[^0-9a-f]%'AND" +
            "LEN(PRINCIPALIDSHA256)=(64)ANDNOTPRINCIPALIDSHA256LIKE'%[^0-9a-f]%')";
        if (SqlServerDefinitionNormalizer.Normalize(definition) != expectedConstraint)
            errors.Add($"{objectName} has an incompatible definition" +
                SqlServerCheckDefinitionDiagnostic.Describe(expectedConstraint, SqlServerDefinitionNormalizer.Normalize(definition)));
    }

    private static async Task ValidateOwnerJobIndexAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var columns = new List<(string Column, int KeyOrdinal, bool Included)>();
        bool? isUnique = null;
        bool? isDisabled = null;
        bool? isHypothetical = null;
        bool? hasFilter = null;
        byte? indexType = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT i.is_unique, i.is_disabled, i.is_hypothetical, i.has_filter, i.type,
                       c.name, ic.key_ordinal, ic.is_included_column
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
                INNER JOIN sys.index_columns AS ic
                    ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                INNER JOIN sys.columns AS c
                    ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND i.name = N'UX_AgentJobs_OwnerJobId'
                ORDER BY ic.index_column_id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                isUnique ??= reader.GetBoolean(0);
                isDisabled ??= reader.GetBoolean(1);
                isHypothetical ??= reader.GetBoolean(2);
                hasFilter ??= reader.GetBoolean(3);
                indexType ??= reader.GetByte(4);
                columns.Add((reader.GetString(5), reader.GetByte(6), reader.GetBoolean(7)));
            }
        }

        if (isUnique is null) return;
        const string objectName = "INDEX:AgentJobs:UX_AgentJobs_OwnerJobId";
        if (isUnique != true || indexType != 2)
            errors.Add($"{objectName} must be a unique nonclustered index");
        if (isDisabled == true || isHypothetical == true)
            errors.Add($"{objectName} must be enabled and non-hypothetical");
        if (hasFilter == true)
            errors.Add($"{objectName} must not be filtered");

        var keyColumns = columns
            .Where(column => !column.Included)
            .OrderBy(column => column.KeyOrdinal)
            .Select(column => column.Column)
            .ToArray();
        var expectedColumns = new[] { "JobId", "TenantIdSha256", "PrincipalIdSha256" };
        if (!keyColumns.SequenceEqual(expectedColumns, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add(
                $"{objectName} must use (JobId, TenantIdSha256, PrincipalIdSha256) as its key columns");
        }
        if (columns.Any(column => column.Included))
            errors.Add($"{objectName} must not contain included columns");
    }

    private static async Task ValidateParentOwnerForeignKeyAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        bool? isDisabled = null;
        bool? isUntrusted = null;
        byte? deleteAction = null;
        byte? updateAction = null;
        var mappings = new List<(string ParentColumn, string ReferencedSchema, string ReferencedTable, string ReferencedColumn)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT fk.is_disabled,
                       fk.is_not_trusted,
                       fk.delete_referential_action,
                       fk.update_referential_action,
                       parent_column.name,
                       referenced_schema.name,
                       referenced_table.name,
                       referenced_column.name
                FROM sys.schemas AS parent_schema
                INNER JOIN sys.tables AS parent_table
                    ON parent_table.schema_id = parent_schema.schema_id
                INNER JOIN sys.foreign_keys AS fk
                    ON fk.parent_object_id = parent_table.object_id
                INNER JOIN sys.foreign_key_columns AS fkc
                    ON fkc.constraint_object_id = fk.object_id
                INNER JOIN sys.columns AS parent_column
                    ON parent_column.object_id = fkc.parent_object_id
                   AND parent_column.column_id = fkc.parent_column_id
                INNER JOIN sys.tables AS referenced_table
                    ON referenced_table.object_id = fkc.referenced_object_id
                INNER JOIN sys.schemas AS referenced_schema
                    ON referenced_schema.schema_id = referenced_table.schema_id
                INNER JOIN sys.columns AS referenced_column
                    ON referenced_column.object_id = fkc.referenced_object_id
                   AND referenced_column.column_id = fkc.referenced_column_id
                WHERE parent_schema.name = N'agent'
                  AND parent_table.name = N'AgentJobs'
                  AND fk.name = N'FK_AgentJobs_ParentJobOwner'
                ORDER BY fkc.constraint_column_id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                isDisabled ??= reader.GetBoolean(0);
                isUntrusted ??= reader.GetBoolean(1);
                deleteAction ??= reader.GetByte(2);
                updateAction ??= reader.GetByte(3);
                mappings.Add((reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
            }
        }

        if (isDisabled is null) return;
        const string objectName = "FOREIGN_KEY:AgentJobs:FK_AgentJobs_ParentJobOwner";
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");
        if (isUntrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (deleteAction != 0 || updateAction != 0)
            errors.Add($"{objectName} must use NO ACTION for update and delete");

        var expectedMappings = new[]
        {
            (ParentColumn: "ParentJobId", ReferencedColumn: "JobId"),
            (ParentColumn: "TenantIdSha256", ReferencedColumn: "TenantIdSha256"),
            (ParentColumn: "PrincipalIdSha256", ReferencedColumn: "PrincipalIdSha256")
        };
        if (mappings.Count != expectedMappings.Length ||
            mappings.Where((mapping, index) =>
                !mapping.ParentColumn.Equals(expectedMappings[index].ParentColumn, StringComparison.OrdinalIgnoreCase) ||
                !mapping.ReferencedSchema.Equals("agent", StringComparison.OrdinalIgnoreCase) ||
                !mapping.ReferencedTable.Equals("AgentJobs", StringComparison.OrdinalIgnoreCase) ||
                !mapping.ReferencedColumn.Equals(expectedMappings[index].ReferencedColumn, StringComparison.OrdinalIgnoreCase)).Any())
        {
            errors.Add(
                $"{objectName} must map (ParentJobId, TenantIdSha256, PrincipalIdSha256) to " +
                "agent.AgentJobs(JobId, TenantIdSha256, PrincipalIdSha256)");
        }
    }

    private static async Task ValidateRetrySuccessorIndexAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var indexColumns = new List<(string Column, int KeyOrdinal, bool IsIncluded)>();
        bool? isUnique = null;
        bool? hasFilter = null;
        bool? isDisabled = null;
        string? filterDefinition = null;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT i.is_unique, i.has_filter, i.filter_definition, i.is_disabled,
                       c.name, ic.key_ordinal, ic.is_included_column
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
                INNER JOIN sys.index_columns AS ic
                    ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                INNER JOIN sys.columns AS c
                    ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND i.name = N'UX_AgentJobs_ParentJobId'
                ORDER BY ic.index_column_id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                isUnique ??= reader.GetBoolean(0);
                hasFilter ??= reader.GetBoolean(1);
                filterDefinition ??= reader.IsDBNull(2) ? null : reader.GetString(2);
                isDisabled ??= reader.GetBoolean(3);
                indexColumns.Add((reader.GetString(4), reader.GetByte(5), reader.GetBoolean(6)));
            }
        }

        if (isUnique is null) return;
        if (isUnique != true)
            errors.Add("INDEX:AgentJobs:UX_AgentJobs_ParentJobId must be unique");
        if (hasFilter != true ||
            SqlServerDefinitionNormalizer.Normalize(filterDefinition) != "(PARENTJOBIDISNOTNULL)")
        {
            errors.Add(
                "INDEX:AgentJobs:UX_AgentJobs_ParentJobId must filter on ParentJobId IS NOT NULL");
        }
        if (isDisabled == true)
            errors.Add("INDEX:AgentJobs:UX_AgentJobs_ParentJobId must be enabled");

        var keyColumns = indexColumns
            .Where(item => !item.IsIncluded)
            .OrderBy(item => item.KeyOrdinal)
            .Select(item => item.Column)
            .ToArray();
        if (keyColumns.Length != 1 ||
            !keyColumns[0].Equals("ParentJobId", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(
                "INDEX:AgentJobs:UX_AgentJobs_ParentJobId must use ParentJobId as its only key column");
        }

        var includedColumns = indexColumns
            .Where(item => item.IsIncluded)
            .Select(item => item.Column)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!includedColumns.Contains("JobId"))
        {
            errors.Add(
                "INDEX:AgentJobs:UX_AgentJobs_ParentJobId must include JobId");
        }
    }

    private static async Task ValidateRetryParentForeignKeyAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        bool? isDisabled = null;
        bool? isUntrusted = null;
        byte? deleteAction = null;
        byte? updateAction = null;
        var mappings = new List<(string ParentColumn, string ReferencedSchema, string ReferencedTable, string ReferencedColumn)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT fk.is_disabled,
                       fk.is_not_trusted,
                       fk.delete_referential_action,
                       fk.update_referential_action,
                       parent_column.name,
                       referenced_schema.name,
                       referenced_table.name,
                       referenced_column.name
                FROM sys.schemas AS parent_schema
                INNER JOIN sys.tables AS parent_table
                    ON parent_table.schema_id = parent_schema.schema_id
                INNER JOIN sys.foreign_keys AS fk
                    ON fk.parent_object_id = parent_table.object_id
                INNER JOIN sys.foreign_key_columns AS fkc
                    ON fkc.constraint_object_id = fk.object_id
                INNER JOIN sys.columns AS parent_column
                    ON parent_column.object_id = fkc.parent_object_id
                   AND parent_column.column_id = fkc.parent_column_id
                INNER JOIN sys.tables AS referenced_table
                    ON referenced_table.object_id = fkc.referenced_object_id
                INNER JOIN sys.schemas AS referenced_schema
                    ON referenced_schema.schema_id = referenced_table.schema_id
                INNER JOIN sys.columns AS referenced_column
                    ON referenced_column.object_id = fkc.referenced_object_id
                   AND referenced_column.column_id = fkc.referenced_column_id
                WHERE parent_schema.name = N'agent'
                  AND parent_table.name = N'AgentJobs'
                  AND fk.name = N'FK_AgentJobs_ParentJob'
                ORDER BY fkc.constraint_column_id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                isDisabled ??= reader.GetBoolean(0);
                isUntrusted ??= reader.GetBoolean(1);
                deleteAction ??= reader.GetByte(2);
                updateAction ??= reader.GetByte(3);
                mappings.Add((reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
            }
        }

        if (isDisabled is null) return;
        const string objectName = "FOREIGN_KEY:AgentJobs:FK_AgentJobs_ParentJob";
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");
        if (isUntrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (deleteAction != 0 || updateAction != 0)
            errors.Add($"{objectName} must use NO ACTION for update and delete");
        if (mappings.Count != 1 ||
            !mappings[0].ParentColumn.Equals("ParentJobId", StringComparison.OrdinalIgnoreCase) ||
            !mappings[0].ReferencedSchema.Equals("agent", StringComparison.OrdinalIgnoreCase) ||
            !mappings[0].ReferencedTable.Equals("AgentJobs", StringComparison.OrdinalIgnoreCase) ||
            !mappings[0].ReferencedColumn.Equals("JobId", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{objectName} must map ParentJobId to agent.AgentJobs.JobId");
        }
    }

    private static async Task ValidateRetryLineageConstraintAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        bool? isDisabled = null;
        bool? isUntrusted = null;
        bool? isNotForReplication = null;
        string? definition = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND cc.name = N'CK_AgentJobs_RetryLineage';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                isDisabled = reader.GetBoolean(0);
                isUntrusted = reader.GetBoolean(1);
                definition = reader.GetString(2);
                isNotForReplication = reader.GetBoolean(3);
            }
        }

        if (isDisabled is null) return;
        const string objectName = "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_RetryLineage";
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");
        if (isUntrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (isNotForReplication == true)
            errors.Add($"{objectName} must apply during replication");

        const string expectedConstraint =
            "(ISJSON(PAYLOAD)=(1)ANDTRY_CAST(JSON_VALUE(PAYLOAD,N'$.attempt')ASINT)ISNOTNULLAND(" +
            "PARENTJOBIDISNULLANDJSON_VALUE(PAYLOAD,N'$.parentJobId')ISNULLAND" +
            "TRY_CAST(JSON_VALUE(PAYLOAD,N'$.attempt')ASINT)=(1)ORPARENTJOBIDISNOTNULLAND" +
            "TRY_CAST(JSON_VALUE(PAYLOAD,N'$.parentJobId')ASUNIQUEIDENTIFIER)=PARENTJOBIDAND" +
            "PARENTJOBID<>JOBIDANDTRY_CAST(JSON_VALUE(PAYLOAD,N'$.attempt')ASINT)>(1)))";
        if (SqlServerDefinitionNormalizer.Normalize(definition) != expectedConstraint)
            errors.Add($"{objectName} has an incompatible definition" +
                SqlServerCheckDefinitionDiagnostic.Describe(expectedConstraint, SqlServerDefinitionNormalizer.Normalize(definition)));
    }

    private static async Task ValidateRetryLineageTopologyAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (1) child.JobId
            FROM agent.AgentJobs AS child
            LEFT JOIN agent.AgentJobs AS parent ON parent.JobId = child.ParentJobId
            WHERE
                (
                    child.ParentJobId IS NULL AND
                    (
                        TRY_CONVERT(int, JSON_VALUE(child.Payload, N'$.attempt')) IS NULL OR
                        TRY_CONVERT(int, JSON_VALUE(child.Payload, N'$.attempt')) <> 1
                    )
                )
                OR
                (
                    child.ParentJobId IS NOT NULL AND
                    (
                        parent.JobId IS NULL OR
                        parent.TenantIdSha256 <> child.TenantIdSha256 OR
                        parent.PrincipalIdSha256 <> child.PrincipalIdSha256 OR
                        parent.Status NOT IN (@SucceededStatus, @FailedStatus, @CancelledStatus) OR
                        TRY_CONVERT(int, JSON_VALUE(child.Payload, N'$.attempt')) IS NULL OR
                        TRY_CONVERT(int, JSON_VALUE(parent.Payload, N'$.attempt')) IS NULL OR
                        CONVERT(bigint, TRY_CONVERT(int, JSON_VALUE(child.Payload, N'$.attempt'))) <>
                            CONVERT(bigint, TRY_CONVERT(int, JSON_VALUE(parent.Payload, N'$.attempt'))) + 1
                    )
                )
            ORDER BY child.JobId;
            """;
        AddTerminalStatusParameters(command);
        var invalidJobId = await command.ExecuteScalarAsync(cancellationToken);
        if (invalidJobId is not null and not DBNull)
        {
            errors.Add(
                "DATA:AgentJobs:RetryLineageTopology must be owner-consistent, rooted at attempt one, and use terminal parents with contiguous attempts");
        }
    }

    private static async Task ValidateDeploymentRouteConstraintAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        bool? isDisabled = null;
        bool? isUntrusted = null;
        bool? isNotForReplication = null;
        string? definition = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND cc.name = N'CK_AgentJobs_DeploymentRouteIdentity';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                isDisabled = reader.GetBoolean(0);
                isUntrusted = reader.GetBoolean(1);
                definition = reader.GetString(2);
                isNotForReplication = reader.GetBoolean(3);
            }
        }

        if (isDisabled is null) return;
        const string objectName = "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_DeploymentRouteIdentity";
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");
        if (isUntrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (isNotForReplication == true)
            errors.Add($"{objectName} must apply during replication");

        const string expectedConstraint =
            "(DEPLOYMENTROUTESCHEMAVERSIONISNULLANDDEPLOYMENTROUTESHA256ISNULLOR" +
            "DEPLOYMENTROUTESCHEMAVERSIONISNOTNULLANDDEPLOYMENTROUTESHA256ISNOTNULLAND" +
            "DEPLOYMENTROUTESCHEMAVERSION=(1)ANDLEN(DEPLOYMENTROUTESHA256)=(64)AND" +
            "NOTDEPLOYMENTROUTESHA256LIKE'%[^0-9a-f]%')";
        if (SqlServerDefinitionNormalizer.Normalize(definition) != expectedConstraint)
            errors.Add($"{objectName} has an incompatible definition" +
                SqlServerCheckDefinitionDiagnostic.Describe(expectedConstraint, SqlServerDefinitionNormalizer.Normalize(definition)));
    }

    private static async Task ValidateNextAttemptConstraintAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        bool? isDisabled = null;
        bool? isUntrusted = null;
        bool? isNotForReplication = null;
        string? definition = null;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND cc.name = N'CK_AgentJobs_NextAttemptAt';
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                isDisabled = reader.GetBoolean(0);
                isUntrusted = reader.GetBoolean(1);
                definition = reader.GetString(2);
                isNotForReplication = reader.GetBoolean(3);
            }
        }

        if (isDisabled is null) return;
        const string objectName = "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_NextAttemptAt";
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");
        if (isUntrusted == true)
            errors.Add($"{objectName} must be trusted");
        if (isNotForReplication == true)
            errors.Add($"{objectName} must apply during replication");

        const string expectedConstraint =
            "(NEXTATTEMPTATISNULLORSTATUS=(1)ANDLEASEOWNERISNULLANDLEASEEXPIRESATISNULL)";
        if (SqlServerDefinitionNormalizer.Normalize(definition) != expectedConstraint)
            errors.Add($"{objectName} has an incompatible definition" +
                SqlServerCheckDefinitionDiagnostic.Describe(expectedConstraint, SqlServerDefinitionNormalizer.Normalize(definition)));
    }

    private static async Task ValidateClaimIndexAsync(
        SqlConnection connection,
        string indexName,
        IReadOnlyList<string> expectedKeyColumns,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        bool? isUnique = null;
        bool? isDisabled = null;
        var keyColumns = new List<(byte Ordinal, string Column)>();
        var includedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT i.is_unique, i.is_disabled, c.name, ic.key_ordinal, ic.is_included_column
                FROM sys.schemas AS s
                INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
                INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
                INNER JOIN sys.index_columns AS ic
                    ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                INNER JOIN sys.columns AS c
                    ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE s.name = N'agent'
                  AND t.name = N'AgentJobs'
                  AND i.name = @IndexName
                ORDER BY ic.index_column_id;
                """;
            command.Parameters.Add(new SqlParameter("@IndexName", SqlDbType.NVarChar, 128) { Value = indexName });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                isUnique ??= reader.GetBoolean(0);
                isDisabled ??= reader.GetBoolean(1);
                var column = reader.GetString(2);
                if (reader.GetBoolean(4))
                    includedColumns.Add(column);
                else
                    keyColumns.Add((reader.GetByte(3), column));
            }
        }

        if (isUnique is null) return;
        var objectName = $"INDEX:AgentJobs:{indexName}";
        if (isUnique == true)
            errors.Add($"{objectName} must be non-unique");
        if (isDisabled == true)
            errors.Add($"{objectName} must be enabled");

        var actualKeyColumns = keyColumns
            .OrderBy(item => item.Ordinal)
            .Select(item => item.Column)
            .ToArray();
        if (!actualKeyColumns.SequenceEqual(expectedKeyColumns, StringComparer.OrdinalIgnoreCase))
            errors.Add(
                $"{objectName} must key exact deployment route before status, retry eligibility, lease time, ordering time, and JobId");

        foreach (var requiredInclude in new[] { "CancellationRequested", "LeaseOwner", "FencingToken" })
        {
            if (!includedColumns.Contains(requiredInclude))
                errors.Add($"{objectName} must include {requiredInclude}");
        }
    }

    private async Task InsertNewEventsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJobSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        long lastPersistedSequence;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT ISNULL(MAX(Sequence), 0)
                FROM agent.AgentJobEvents WITH (UPDLOCK, HOLDLOCK)
                WHERE JobId = @JobId;
                """;
            AddJobId(command, snapshot.Job.JobId);
            lastPersistedSequence = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        }

        var newEvents = snapshot.Events
            .Where(jobEvent => jobEvent.Sequence > lastPersistedSequence)
            .OrderBy(jobEvent => jobEvent.Sequence)
            .ToArray();
        if (newEvents.Length == 0) return;

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO agent.AgentJobEvents(JobId, Sequence, Payload, CreatedAt)
            VALUES(@JobId, @Sequence, @Payload, @CreatedAt);
            """;
        AddJobId(insert, snapshot.Job.JobId);
        var sequenceParameter = insert.Parameters.Add("@Sequence", SqlDbType.BigInt);
        var payloadParameter = insert.Parameters.Add("@Payload", SqlDbType.NVarChar, -1);
        var createdAtParameter = insert.Parameters.Add("@CreatedAt", SqlDbType.DateTimeOffset);

        foreach (var jobEvent in newEvents)
        {
            sequenceParameter.Value = jobEvent.Sequence;
            payloadParameter.Value = SerializeEventPayload(jobEvent);
            createdAtParameter.Value = jobEvent.Progress.Timestamp;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task<IReadOnlyList<AgentJobEvent>> LoadEventsAfterAsync(
        SqlConnection connection,
        Guid jobId,
        long afterSequence,
        int? maxCount,
        AgentResourceOwner? owner,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = owner is null
            ? maxCount.HasValue
                ? """
                    SELECT TOP (@MaxCount) Sequence, Payload
                    FROM agent.AgentJobEvents
                    WHERE JobId = @JobId AND Sequence > @AfterSequence
                    ORDER BY Sequence;
                    """
                : """
                    SELECT Sequence, Payload
                    FROM agent.AgentJobEvents
                    WHERE JobId = @JobId AND Sequence > @AfterSequence
                    ORDER BY Sequence;
                    """
            : maxCount.HasValue
                ? """
                    SELECT TOP (@MaxCount) jobEvent.Sequence, jobEvent.Payload
                    FROM agent.AgentJobEvents AS jobEvent
                    INNER JOIN agent.AgentJobs AS job ON job.JobId = jobEvent.JobId
                    WHERE jobEvent.JobId = @JobId
                      AND job.TenantIdSha256 = @TenantIdSha256
                      AND job.PrincipalIdSha256 = @PrincipalIdSha256
                      AND jobEvent.Sequence > @AfterSequence
                    ORDER BY jobEvent.Sequence;
                    """
                : """
                    SELECT jobEvent.Sequence, jobEvent.Payload
                    FROM agent.AgentJobEvents AS jobEvent
                    INNER JOIN agent.AgentJobs AS job ON job.JobId = jobEvent.JobId
                    WHERE jobEvent.JobId = @JobId
                      AND job.TenantIdSha256 = @TenantIdSha256
                      AND job.PrincipalIdSha256 = @PrincipalIdSha256
                      AND jobEvent.Sequence > @AfterSequence
                    ORDER BY jobEvent.Sequence;
                    """;
        AddJobId(command, jobId);
        if (owner is not null) AddOwner(command, owner);
        command.Parameters.Add(new SqlParameter("@AfterSequence", SqlDbType.BigInt) { Value = afterSequence });
        if (maxCount.HasValue)
            command.Parameters.Add(new SqlParameter("@MaxCount", SqlDbType.Int) { Value = maxCount.Value });
        await using var reader = await ExecutePayloadReaderAsync(command, cancellationToken);
        return await ReadEventBatchAsync(reader, jobId, reverse: false, cancellationToken);
    }

    private Task<IReadOnlyList<AgentJobEvent>> LoadRecentEventsAsync(
        SqlConnection connection,
        Guid jobId,
        int maxCount,
        CancellationToken cancellationToken,
        SqlAgentJobPayloadReadBudget budget) =>
        LoadRecentEventsAsync(connection, transaction: null, jobId, maxCount, cancellationToken, budget);

    private async Task<IReadOnlyList<AgentJobEvent>> LoadRecentEventsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid jobId,
        int maxCount,
        CancellationToken cancellationToken,
        SqlAgentJobPayloadReadBudget budget)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT TOP (@MaxCount) Sequence, Payload
            FROM agent.AgentJobEvents
            WHERE JobId = @JobId
            ORDER BY Sequence DESC;
            """;
        AddJobId(command, jobId);
        command.Parameters.Add(new SqlParameter("@MaxCount", SqlDbType.Int) { Value = maxCount });
        await using var reader = await ExecutePayloadReaderAsync(command, cancellationToken);
        return await ReadEventBatchAsync(reader, jobId, reverse: true, cancellationToken, budget);
    }

    internal async Task<IReadOnlyList<AgentJobEvent>> ReadEventBatchAsync(
        DbDataReader reader,
        Guid jobId,
        bool reverse,
        CancellationToken cancellationToken,
        SqlAgentJobPayloadReadBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new SqlAgentJobPayloadReadBudget(_maxReadPayloadUtf8Bytes);
        var events = new List<AgentJobEvent>();
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sequence = reader.GetInt64(0);
            events.Add(DeserializeEvent(jobId, sequence,
                await ReadPayloadAsync(reader, 1, jobId, sequence, cancellationToken, budget)));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (reverse) events.Reverse();
        return events;
    }

    private static void AddTerminalStatusParameters(SqlCommand command)
    {
        command.Parameters.Add(new SqlParameter("@SucceededStatus", SqlDbType.TinyInt)
        {
            Value = SucceededStatus
        });
        command.Parameters.Add(new SqlParameter("@FailedStatus", SqlDbType.TinyInt)
        {
            Value = FailedStatus
        });
        command.Parameters.Add(new SqlParameter("@CancelledStatus", SqlDbType.TinyInt)
        {
            Value = CancelledStatus
        });
    }

    private static async Task AssertRetryParentTopologyAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJobSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (snapshot.Job.ParentJobId is not { } parentJobId) return;

        byte parentStatus;
        int? parentAttempt;
        AgentResourceOwner parentOwner;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT Status,
                       TRY_CONVERT(int, JSON_VALUE(Payload, N'$.attempt')),
                       TenantIdSha256,
                       PrincipalIdSha256
                FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
                WHERE JobId = @ParentJobId;
                """;
            command.Parameters.Add(new SqlParameter("@ParentJobId", SqlDbType.UniqueIdentifier)
            {
                Value = parentJobId
            });

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    $"Retry parent {parentJobId} does not exist in durable storage.");
            }

            parentStatus = reader.GetByte(0);
            parentAttempt = reader.IsDBNull(1) ? null : reader.GetInt32(1);
            parentOwner = ReadOwner(reader, 2, 3, parentJobId);
        }

        if (parentOwner != snapshot.Owner)
        {
            throw new InvalidOperationException(
                $"Retry parent {parentJobId} belongs to a different resource owner.");
        }

        if (parentStatus is not (SucceededStatus or FailedStatus or CancelledStatus))
        {
            throw new InvalidOperationException(
                $"Retry parent {parentJobId} must be terminal before creating its successor.");
        }

        var expectedAttempt = parentAttempt is { } persistedParentAttempt
            ? (long)persistedParentAttempt + 1
            : -1;
        if (snapshot.Job.Attempt != expectedAttempt)
        {
            throw new InvalidOperationException(
                $"Retry successor attempt must be exactly parent attempt plus one; parent {parentJobId} has invalid or incompatible attempt metadata.");
        }
    }

    private static async Task AssertTerminalParentRegressionIsSafeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJobSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (snapshot.Job.IsTerminal) return;

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT TOP (1) JobId, TenantIdSha256, PrincipalIdSha256
            FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, INDEX(UX_AgentJobs_ParentJobId))
            WHERE ParentJobId = @JobId
            OPTION (RECOMPILE);
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
        {
            Value = snapshot.Job.JobId
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var successorJobId = reader.GetGuid(0);
            var successorOwner = ReadOwner(reader, 1, 2, successorJobId);
            if (successorOwner != snapshot.Owner)
            {
                throw new InvalidOperationException(
                    $"Retry successor {successorJobId} belongs to a different resource owner.");
            }

            throw new InvalidOperationException(
                $"Agent job {snapshot.Job.JobId} must remain terminal because it has a durable retry successor.");
        }
    }

    private static async Task AssertDecisionIdempotencyImmutableAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJobSnapshot snapshot,
        bool allowOnInsert,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT TenantIdSha256, PrincipalIdSha256,
                   DecisionIdempotencyKeyHash, DecisionIdempotencyRequestHash
            FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
            WHERE JobId = @JobId;
            """;
        AddJobId(command, snapshot.Job.JobId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            if (!allowOnInsert && snapshot.DecisionIdempotency is not null)
            {
                throw new InvalidOperationException(
                    "Decision idempotency metadata may only be created by the atomic decision submission boundary.");
            }
            return;
        }

        var persistedOwner = ReadOwner(reader, 0, 1, snapshot.Job.JobId);
        if (persistedOwner != snapshot.Owner)
        {
            throw new InvalidOperationException(
                $"Agent job {snapshot.Job.JobId} resource owner is immutable.");
        }

        var persisted = ReadDecisionIdempotency(reader, 2, 3);
        if (persisted is null)
        {
            if (snapshot.DecisionIdempotency is not null)
            {
                throw new InvalidOperationException(
                    "Decision idempotency metadata may only be added by the atomic decision submission boundary.");
            }
            return;
        }

        if (snapshot.DecisionIdempotency is null || snapshot.DecisionIdempotency != persisted)
        {
            throw new InvalidOperationException(
                "Decision idempotency metadata is immutable and cannot be removed or changed after submission.");
        }
    }

    private static async Task AssertRetryLineageImmutableAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJobSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT ParentJobId,
                   TRY_CONVERT(int, JSON_VALUE(Payload, N'$.attempt')),
                   TenantIdSha256,
                   PrincipalIdSha256
            FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
            WHERE JobId = @JobId;
            """;
        AddJobId(command, snapshot.Job.JobId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return;

        var persistedParentJobId = reader.IsDBNull(0) ? (Guid?)null : reader.GetGuid(0);
        var persistedAttempt = reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1);
        var persistedOwner = ReadOwner(reader, 2, 3, snapshot.Job.JobId);
        if (persistedOwner != snapshot.Owner)
        {
            throw new InvalidOperationException(
                $"Agent job {snapshot.Job.JobId} resource owner is immutable.");
        }
        if (persistedParentJobId != snapshot.Job.ParentJobId ||
            persistedAttempt != snapshot.Job.Attempt)
        {
            throw new InvalidOperationException(
                $"Agent job {snapshot.Job.JobId} retry lineage metadata is immutable.");
        }
    }

    private AgentJobSnapshot PrepareDecisionCandidateForPersistence(
        AgentJobSnapshot candidate,
        AgentJobDecisionIdempotency idempotency)
    {
        // SubmitDecisionAsync may be raced or retried by multiple callers. Append the durable
        // ledger projection to a private copy so a failed SQL compare-and-set cannot mutate the
        // caller's shared candidate or make a later retry serialize an entry twice.
        var clonedJob = DeserializePayload<AgentRunJob>(SerializeJobPayload(candidate.Job));
        var prepared = candidate with
        {
            Job = clonedJob,
            Events = [.. candidate.Events]
        };
        var checkpoint = prepared.Job.Result?.Approval
            ?? throw new ArgumentException(
                "A prepared decision snapshot requires an approval checkpoint.",
                nameof(candidate));
        var history = checkpoint.DecisionIdempotencyHistory
            ?? throw new ArgumentException(
                "A prepared decision snapshot requires a decision idempotency history collection.",
                nameof(candidate));
        if (checkpoint.DecisionRetryGeneration < 0 ||
            history.Count != checkpoint.DecisionRetryGeneration)
        {
            throw new ArgumentException(
                "A prepared decision snapshot must carry the complete prior decision generations.",
                nameof(candidate));
        }
        if (!checkpoint.DecisionOperationId.HasValue ||
            checkpoint.DecisionOperationId == Guid.Empty)
        {
            throw new ArgumentException(
                "A prepared decision snapshot requires a non-empty operation identifier.",
                nameof(candidate));
        }

        var operationIds = new HashSet<Guid>();
        var keyHashes = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < history.Count; index++)
        {
            var entry = history[index];
            if (entry.RetryGeneration != index ||
                !IsSha256Hex(entry.KeyHash) ||
                !IsSha256Hex(entry.RequestHash) ||
                !entry.DecisionOperationId.HasValue ||
                entry.DecisionOperationId == Guid.Empty ||
                !operationIds.Add(entry.DecisionOperationId.Value) ||
                !keyHashes.Add(entry.KeyHash))
            {
                throw new ArgumentException(
                    "Decision idempotency history must be contiguous, append-only, and canonical.",
                    nameof(candidate));
            }
        }
        if (operationIds.Contains(checkpoint.DecisionOperationId.Value) ||
            keyHashes.Contains(idempotency.KeyHash))
        {
            throw new ArgumentException(
                "A retry generation requires a new decision key and operation identifier.",
                nameof(candidate));
        }

        history.Add(new ApprovalDecisionIdempotencyEntry(
            checkpoint.DecisionRetryGeneration,
            idempotency.KeyHash,
            idempotency.RequestHash,
            checkpoint.DecisionOperationId));
        ValidatePersistedDecisionHistory(prepared);
        return prepared;
    }

    private static void ValidatePersistedDecisionHistory(AgentJobSnapshot snapshot)
    {
        var checkpoint = snapshot.Job.Result?.Approval;
        var history = checkpoint?.DecisionIdempotencyHistory;
        if (checkpoint is null || history is null || history.Count == 0 ||
            snapshot.DecisionIdempotency is null ||
            checkpoint.DecisionRetryGeneration < 0 ||
            history.Count != checkpoint.DecisionRetryGeneration + 1)
        {
            throw new ArgumentException(
                "A persisted decision requires one canonical ledger entry per retry generation.",
                nameof(snapshot));
        }

        for (var index = 0; index < history.Count; index++)
        {
            var entry = history[index];
            if (entry.RetryGeneration != index ||
                !IsSha256Hex(entry.KeyHash) ||
                !IsSha256Hex(entry.RequestHash) ||
                !entry.DecisionOperationId.HasValue ||
                entry.DecisionOperationId == Guid.Empty)
            {
                throw new ArgumentException(
                    "Persisted decision history contains an invalid ledger entry.",
                    nameof(snapshot));
            }
        }

        var latest = history[^1];
        if (!string.Equals(latest.KeyHash, snapshot.DecisionIdempotency.KeyHash, StringComparison.Ordinal) ||
            !string.Equals(latest.RequestHash, snapshot.DecisionIdempotency.RequestHash, StringComparison.Ordinal) ||
            latest.DecisionOperationId != checkpoint.DecisionOperationId)
        {
            throw new ArgumentException(
                "Persisted decision history does not match the current decision identity.",
                nameof(snapshot));
        }
    }

    private string SerializeJobPayload(AgentRunJob job) =>
        SqlAgentJobPayloadCodec.Serialize(job, _jsonOptions, _maxJobPayloadUtf8Bytes);

    private string SerializeEventPayload(AgentJobEvent jobEvent) =>
        SqlAgentJobPayloadCodec.Serialize(jobEvent, _jsonOptions, _maxEventPayloadUtf8Bytes);

    private async ValueTask<string> ReadPayloadAsync(
        DbDataReader reader, int ordinal, Guid jobId, long? sequence, CancellationToken cancellationToken,
        SqlAgentJobPayloadReadBudget budget)
    {
        try
        {
            using var textReader = reader.GetTextReader(ordinal);
            return await budget.ReadAsync(textReader,
                sequence.HasValue ? _maxEventPayloadUtf8Bytes : _maxJobPayloadUtf8Bytes, cancellationToken);
        }
        catch (JsonException)
        {
            if (sequence is { } eventSequence)
            {
                _logger.LogError("Invalid SQL agent job event payload for {JobId}/{Sequence}", jobId, eventSequence);
                throw new InvalidOperationException(
                    $"SQL agent job event {jobId}/{eventSequence} contains an invalid payload.");
            }
            _logger.LogError("Invalid SQL agent job payload for {JobId}", jobId);
            throw new InvalidOperationException($"SQL agent job {jobId} contains an invalid payload.");
        }
    }

    private AgentRunJob DeserializeJob(
        Guid jobId,
        AgentResourceOwner owner,
        byte statusValue,
        string payload,
        bool cancellationRequested,
        DateTimeOffset? nextAttemptAt = null,
        Guid? parentJobId = null)
    {
        if (!Enum.IsDefined(typeof(AgentJobStatus), (int)statusValue))
            throw new InvalidOperationException($"SQL agent job {jobId} has invalid status {statusValue}.");

        try
        {
            SqlAgentJobPayloadCodec.Validate(payload, _maxJobPayloadUtf8Bytes);
            var job = DeserializePayload<AgentRunJob>(payload);
            if (job.Request is null)
                throw new JsonException("Payload request is null.");
            ValidateExecutionState(job);
            if (job.ParentJobId != parentJobId ||
                parentJobId == jobId ||
                job.Attempt <= 0 ||
                (parentJobId is null && job.Attempt != 1) ||
                (parentJobId is not null && job.Attempt <= 1))
            {
                throw new JsonException(
                    "Payload retry lineage does not match the immutable structured lineage.");
            }

            job.JobId = jobId;
            job.Status = (AgentJobStatus)statusValue;
            job.CancellationRequested = cancellationRequested;
            job.NextAttemptAt = nextAttemptAt;
            job.Request.ResourceOwner = owner;
            if (job.Result is not null)
                job.Result.ResourceOwner = owner;
            return job;
        }
        catch (JsonException)
        {
            // Parser diagnostics can contain persisted property names or values.
            _logger.LogError("Invalid SQL agent job payload for {JobId}", jobId);
            throw new InvalidOperationException($"SQL agent job {jobId} contains an invalid payload.");
        }
    }

    private AgentJobEvent DeserializeEvent(Guid jobId, long sequence, string payload)
    {
        try
        {
            SqlAgentJobPayloadCodec.Validate(payload, _maxEventPayloadUtf8Bytes);
            var jobEvent = DeserializePayload<AgentJobEvent>(payload);
            if (jobEvent.Progress is null)
                throw new JsonException("Payload progress is null.");
            if (!Enum.IsDefined(jobEvent.Progress.Status))
                throw new JsonException("Payload progress status is undefined.");
            jobEvent.JobId = jobId;
            jobEvent.Sequence = sequence;
            return jobEvent;
        }
        catch (JsonException)
        {
            _logger.LogError("Invalid SQL agent job event payload for {JobId}/{Sequence}", jobId, sequence);
            throw new InvalidOperationException(
                $"SQL agent job event {jobId}/{sequence} contains an invalid payload.");
        }
    }

    private static void ValidateExecutionState(AgentRunJob job)
    {
        // The legacy enum converter accepts undefined integers. Control fields must belong
        // to their finite domain, but defined numeric encodings and optional state remain valid.
        // Do not validate the payload JobId/Status/owner that authoritative SQL columns replace.
        if (!Enum.IsDefined(job.RunStatus) ||
            !Enum.IsDefined(job.Request.ApprovalMode) ||
            (job.WaitState is { } waitState && !Enum.IsDefined(waitState.Kind)))
        {
            throw new JsonException("Payload execution state is undefined.");
        }

        if (job.Result is not { } result) return;
        if (!Enum.IsDefined(result.Status))
            throw new JsonException("Payload result status is undefined.");

        if (result.Approval is not { } approval) return;
        if (!Enum.IsDefined(approval.IntegrationMode) ||
            (approval.DecisionPhase is { } phase && !Enum.IsDefined(phase)))
        {
            throw new JsonException("Payload approval state is undefined.");
        }
    }

    private static T DeserializePayload<T>(string payload) where T : class
    {
        // Inspect ignored extension objects and array values too: the typed serializer
        // may skip them. Name decoding is ordinal here; typed case aliases are checked
        // separately by RestoreJsonOptions without conflating distinct dictionary keys.
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
            MaxDepth = RestoreJsonOptions.MaxDepth
        });
        return document.RootElement.Deserialize<T>(RestoreJsonOptions)
            ?? throw new JsonException("Payload deserialized to null.");
    }

    private static AgentResourceOwner? ReadOptionalOwner(
        string? tenantIdSha256,
        string? principalIdSha256,
        string configurationPath)
    {
        var tenantMissing = string.IsNullOrWhiteSpace(tenantIdSha256);
        var principalMissing = string.IsNullOrWhiteSpace(principalIdSha256);
        if (tenantMissing && principalMissing) return null;
        if (tenantMissing || principalMissing)
        {
            throw new InvalidOperationException(
                $"{configurationPath} must configure both TenantIdSha256 and PrincipalIdSha256.");
        }

        try
        {
            return new AgentResourceOwner(tenantIdSha256!, principalIdSha256!);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(
                $"{configurationPath} must use canonical lowercase SHA-256 tenant and principal digests.",
                exception);
        }
    }

    private static AgentJobSnapshot BindLegacySnapshotOwner(
        AgentJobSnapshot snapshot,
        AgentResourceOwner owner)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(owner);
        if (snapshot.Job?.Request is null)
            throw new InvalidOperationException("A legacy JSON job snapshot has no request payload.");

        snapshot.Job.Request.ResourceOwner = owner;
        if (snapshot.Job.Result is not null)
            snapshot.Job.Result.ResourceOwner = owner;
        return snapshot with { Owner = owner };
    }

    private static AgentResourceOwner ReadOwner(
        DbDataReader reader,
        int tenantOrdinal,
        int principalOrdinal,
        Guid jobId)
    {
        var tenantHash = reader.IsDBNull(tenantOrdinal) ? null : reader.GetString(tenantOrdinal);
        var principalHash = reader.IsDBNull(principalOrdinal) ? null : reader.GetString(principalOrdinal);
        if (tenantHash is null || principalHash is null)
            throw new InvalidOperationException($"SQL agent job {jobId} has no resource owner.");

        try
        {
            return new AgentResourceOwner(tenantHash, principalHash);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(
                $"SQL agent job {jobId} has a non-canonical resource owner.",
                exception);
        }
    }

    private static AgentJobIdempotency? ReadIdempotency(
        DbDataReader reader,
        int keyHashOrdinal,
        int requestHashOrdinal)
    {
        var keyHash = reader.IsDBNull(keyHashOrdinal) ? null : reader.GetString(keyHashOrdinal);
        var requestHash = reader.IsDBNull(requestHashOrdinal) ? null : reader.GetString(requestHashOrdinal);
        if (keyHash is null && requestHash is null) return null;
        if (keyHash is null || requestHash is null)
            throw new InvalidOperationException("SQL agent job contains incomplete idempotency metadata.");

        if (!IsSha256Hex(keyHash) || !IsSha256Hex(requestHash))
            throw new InvalidOperationException(
                "SQL agent job idempotency metadata must contain lowercase SHA-256 hex digests.");

        return new AgentJobIdempotency(keyHash, requestHash);
    }

    private static AgentJobDecisionIdempotency? ReadDecisionIdempotency(
        DbDataReader reader,
        int keyHashOrdinal,
        int requestHashOrdinal)
    {
        var keyHash = reader.IsDBNull(keyHashOrdinal) ? null : reader.GetString(keyHashOrdinal);
        var requestHash = reader.IsDBNull(requestHashOrdinal) ? null : reader.GetString(requestHashOrdinal);
        if (keyHash is null && requestHash is null) return null;
        if (keyHash is null || requestHash is null)
            throw new InvalidOperationException("SQL agent job contains incomplete decision idempotency metadata.");

        if (!IsSha256Hex(keyHash) || !IsSha256Hex(requestHash))
        {
            throw new InvalidOperationException(
                "SQL agent job decision idempotency metadata must contain lowercase SHA-256 hex digests.");
        }

        return new AgentJobDecisionIdempotency(keyHash, requestHash);
    }

    private static void ValidateSnapshot(AgentJobSnapshot snapshot)
    {
        if (snapshot.Job is null)
            throw new ArgumentException("A job snapshot must contain a job.", nameof(snapshot));
        if (snapshot.Owner is null ||
            !AgentResourceOwner.IsCanonicalLowerSha256(snapshot.Owner.TenantIdSha256) ||
            !AgentResourceOwner.IsCanonicalLowerSha256(snapshot.Owner.PrincipalIdSha256))
        {
            throw new ArgumentException(
                "A job snapshot must contain a canonical tenant/principal resource owner.",
                nameof(snapshot));
        }
        if (snapshot.Job.Request is null)
            throw new ArgumentException("A job snapshot must contain a request.", nameof(snapshot));
        if (snapshot.Job.Request.ResourceOwner != snapshot.Owner)
        {
            throw new ArgumentException(
                "A job snapshot request resource owner must match the durable snapshot owner.",
                nameof(snapshot));
        }
        if (snapshot.Job.Result is not null && snapshot.Job.Result.ResourceOwner != snapshot.Owner)
        {
            throw new ArgumentException(
                "A job snapshot result resource owner must match the durable snapshot owner.",
                nameof(snapshot));
        }
        if (snapshot.Job.JobId == Guid.Empty)
            throw new ArgumentException("A job snapshot must have a non-empty job identifier.", nameof(snapshot));
        if (snapshot.Job.ParentJobId == Guid.Empty)
            throw new ArgumentException("A retry parent identifier cannot be empty.", nameof(snapshot));
        if (snapshot.Job.ParentJobId == snapshot.Job.JobId)
            throw new ArgumentException("A job cannot be its own retry parent.", nameof(snapshot));
        if (snapshot.Job.Attempt <= 0)
            throw new ArgumentException("A job attempt must be positive.", nameof(snapshot));
        if (snapshot.Job.ParentJobId is null && snapshot.Job.Attempt != 1)
            throw new ArgumentException("A root job attempt must be one.", nameof(snapshot));
        if (snapshot.Job.ParentJobId is not null && snapshot.Job.Attempt <= 1)
            throw new ArgumentException("A retry successor attempt must be greater than one.", nameof(snapshot));
        if (snapshot.Events is null)
            throw new ArgumentException("A job snapshot must contain an event collection.", nameof(snapshot));
        ValidateIdempotency(snapshot.Idempotency);
        ValidateDecisionIdempotency(snapshot.DecisionIdempotency);
        if (snapshot.Job.DeveloperReceiptSigningRecoveryCount < 0)
        {
            throw new ArgumentException(
                "DeveloperReceiptSigningRecoveryCount cannot be negative.",
                nameof(snapshot));
        }
        if (snapshot.Job.SourceLeaseRecoveryCount < 0)
            throw new ArgumentException("SourceLeaseRecoveryCount cannot be negative.", nameof(snapshot));
        if (snapshot.Job.NextAttemptAt is not null && snapshot.Job.Status != AgentJobStatus.Running)
        {
            throw new ArgumentException(
                "NextAttemptAt is only valid for a released Running job.",
                nameof(snapshot));
        }

        long previousSequence = 0;
        foreach (var jobEvent in snapshot.Events.OrderBy(item => item.Sequence))
        {
            if (jobEvent.JobId != snapshot.Job.JobId)
                throw new ArgumentException("Every event must belong to the snapshot job.", nameof(snapshot));
            if (jobEvent.Sequence <= 0 || jobEvent.Sequence == previousSequence)
                throw new ArgumentException("Event sequences must be unique positive integers.", nameof(snapshot));
            previousSequence = jobEvent.Sequence;
        }
    }

    private static AgentJobEvent? ValidateCancellationAcknowledgementSnapshot(
        AgentJobSnapshot snapshot,
        bool releaseLease)
    {
        var terminalEvent = snapshot.Events
            .OrderByDescending(jobEvent => jobEvent.Sequence)
            .FirstOrDefault();
        var hasCancellationTerminalEvent = string.Equals(
            terminalEvent?.Progress.EventType,
            "job.cancelled",
            StringComparison.Ordinal);

        if (snapshot.Job.Status != AgentJobStatus.Cancelled)
        {
            if (hasCancellationTerminalEvent)
                throw new ArgumentException(
                    "A job.cancelled terminal event requires a Cancelled job snapshot.",
                    nameof(snapshot));
            return null;
        }

        if (snapshot.Job.RunStatus != AgentRunStatus.Cancelled ||
            snapshot.Job.CompletedAt is null ||
            snapshot.Job.WaitState is not null)
        {
            throw new ArgumentException(
                "A Cancelled leased snapshot must have an exact terminal cancellation shape.",
                nameof(snapshot));
        }

        if (!snapshot.Job.CancellationRequested)
        {
            if (hasCancellationTerminalEvent)
                throw new ArgumentException(
                    "A job.cancelled terminal event requires CancellationRequested=true.",
                    nameof(snapshot));
            return null;
        }

        if (!releaseLease)
            throw new ArgumentException(
                "A cancellation acknowledgement must release its execution lease.",
                nameof(releaseLease));
        if (snapshot.Job.Result is not null)
            throw new ArgumentException(
                "A cancellation acknowledgement must not persist an execution result.",
                nameof(snapshot));
        if (terminalEvent is null ||
            terminalEvent.Sequence != snapshot.Job.LastEventSequence ||
            !hasCancellationTerminalEvent ||
            terminalEvent.Progress.Status != AgentRunStatus.Cancelled ||
            terminalEvent.Progress.Timestamp == default)
        {
            throw new ArgumentException(
                "A cancellation acknowledgement requires the exact final job.cancelled event.",
                nameof(snapshot));
        }

        return terminalEvent;
    }

    private static void ValidateIdempotency(AgentJobIdempotency? idempotency)
    {
        if (idempotency is null) return;
        if (!IsSha256Hex(idempotency.KeyHash) || !IsSha256Hex(idempotency.RequestHash))
            throw new ArgumentException(
                "Idempotency metadata must contain lowercase SHA-256 hex digests.",
                nameof(idempotency));
    }

    private static void ValidateDecisionIdempotency(AgentJobDecisionIdempotency? idempotency)
    {
        if (idempotency is null) return;
        if (!IsSha256Hex(idempotency.KeyHash) || !IsSha256Hex(idempotency.RequestHash))
        {
            throw new ArgumentException(
                "Decision idempotency metadata must contain lowercase SHA-256 hex digests.",
                nameof(idempotency));
        }
    }

    private static void RejectDecisionIdempotencyOnLegacyDecisionBoundary(AgentJobSnapshot snapshot)
    {
        if (snapshot.DecisionIdempotency is null) return;

        throw new ArgumentException(
            "Decision idempotency metadata is reserved for the atomic SubmitDecisionAsync boundary and " +
            "cannot be supplied to legacy decision mutation methods.",
            nameof(snapshot));
    }

    private static void ValidateCancellationIdempotency(AgentJobCancellationIdempotency? idempotency)
    {
        if (idempotency is null) return;
        if (!IsSha256Hex(idempotency.KeyHash) || !IsSha256Hex(idempotency.RequestHash))
        {
            throw new ArgumentException(
                "Cancellation idempotency metadata must contain lowercase SHA-256 hex digests.",
                nameof(idempotency));
        }
    }

    private static bool IsSha256Hex(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsDecisionStatus(AgentJobStatus status) =>
        status is AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting;

    private static bool IsLeaseExecutionStatus(AgentJobStatus status) =>
        status == AgentJobStatus.Running || IsDecisionStatus(status);
    private static void ValidateLeaseOwner(string leaseOwner)
    {
        if (string.IsNullOrWhiteSpace(leaseOwner))
            throw new ArgumentException("Lease owner must not be empty.", nameof(leaseOwner));
        if (leaseOwner.Length > MaximumLeaseOwnerLength)
            throw new ArgumentOutOfRangeException(
                nameof(leaseOwner),
                $"Lease owner must not exceed {MaximumLeaseOwnerLength} characters.");
    }

    private static SqlParameter CreateLeaseOwnerParameter(string leaseOwner) =>
        new("@LeaseOwner", SqlDbType.NVarChar, MaximumLeaseOwnerLength) { Value = leaseOwner };

    private static int GetLeaseDurationMilliseconds(TimeSpan leaseDuration)
    {
        if (leaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), "Lease duration must be positive.");
        var milliseconds = Math.Ceiling(leaseDuration.TotalMilliseconds);
        if (milliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(
                nameof(leaseDuration),
                $"Lease duration must not exceed {TimeSpan.FromMilliseconds(int.MaxValue)}.");
        return checked((int)milliseconds);
    }

    private static void AddJournalLeaseParameters(
        SqlCommand command,
        AgentJournalExecutionLease lease)
    {
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = lease.RunId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = lease.RunAttemptId
        });
        command.Parameters.Add(CreateLeaseOwnerParameter(lease.LeaseOwner));
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = lease.FencingToken
        });
    }

    private static void AddCommandApprovalSuspensionParameters(
        SqlCommand command,
        AgentCommandApprovalSuspension request,
        int approvalDurationSeconds)
    {
        var binding = request.Binding;
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
        {
            Value = request.ApprovalId
        });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = request.OperationId
        });
        command.Parameters.Add(new SqlParameter("@ProjectScopeSchemaVersion", SqlDbType.SmallInt)
        {
            Value = request.ProjectScopeSchemaVersion
        });
        AddDigest(command, "@ProjectScopeSha256", request.ProjectScopeSha256);
        command.Parameters.Add(new SqlParameter("@ApprovalDurationSeconds", SqlDbType.Int)
        {
            Value = approvalDurationSeconds
        });
        command.Parameters.Add(new SqlParameter("@RequestSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.RequestSchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@CommandFingerprintSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.CommandFingerprintSchemaVersion
        });
        AddDigest(command, "@CommandFingerprintSha256", binding.CommandFingerprintSha256);
        command.Parameters.Add(new SqlParameter("@WorkspaceFingerprintSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.WorkspaceFingerprintSchemaVersion
        });
        AddDigest(command, "@WorkspaceFingerprintSha256", binding.WorkspaceFingerprintSha256);
        command.Parameters.Add(new SqlParameter("@HardPolicySchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.HardPolicySchemaVersion
        });
        AddDigest(command, "@HardPolicySha256", binding.HardPolicySha256);
        command.Parameters.Add(new SqlParameter("@AuthorizationPolicySchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.AuthorizationPolicySchemaVersion
        });
        AddDigest(command, "@AuthorizationPolicySha256", binding.AuthorizationPolicySha256);
        command.Parameters.Add(new SqlParameter("@ExecutionEnvironmentSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.ExecutionEnvironmentSchemaVersion
        });
        AddDigest(command, "@ExecutionEnvironmentSha256", binding.ExecutionEnvironmentSha256);
        command.Parameters.Add(new SqlParameter("@TargetEnvironmentSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.TargetEnvironmentSchemaVersion
        });
        AddDigest(command, "@TargetEnvironmentSha256", binding.TargetEnvironmentSha256);
        command.Parameters.Add(new SqlParameter("@ToolArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.ToolArtifactSchemaVersion
        });
        AddDigest(command, "@ToolArtifactSha256", binding.ToolArtifactSha256);
        AddDigest(command, "@OperationInputHash", binding.OperationInputHash);
        command.Parameters.Add(new SqlParameter("@RequestReasonCode", SqlDbType.NVarChar, 128)
        {
            Value = request.RequestReasonCode
        });
        AddDigest(command, "@ActorSha256", request.ActorSha256);
        AddDigest(command, "@IdempotencyKeySha256", request.IdempotencyKeySha256);
        command.Parameters.Add(new SqlParameter("@TicketSha256", SqlDbType.VarChar, 128)
        {
            Value = request.TicketSha256 is null ? DBNull.Value : request.TicketSha256
        });
    }

    private static void AddDigest(SqlCommand command, string name, string value) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.VarChar, 128) { Value = value });

    private void AddSnapshotParameters(
        SqlCommand command,
        AgentJobSnapshot snapshot,
        bool includeCreatedAt = true)
    {
        AddJobId(command, snapshot.Job.JobId);
        AddOwner(command, snapshot.Owner);
        command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt) { Value = (int)snapshot.Job.Status });
        command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1)
        {
            Value = SerializeJobPayload(snapshot.Job)
        });
        if (includeCreatedAt)
            command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset)
            {
                Value = snapshot.Job.CreatedAt
            });
        command.Parameters.Add(new SqlParameter("@CancellationRequested", SqlDbType.Bit)
        {
            Value = snapshot.Job.CancellationRequested
        });
        command.Parameters.Add(new SqlParameter("@NextAttemptAt", SqlDbType.DateTimeOffset)
        {
            Value = snapshot.Job.NextAttemptAt is { } nextAttemptAt ? nextAttemptAt : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@ParentJobId", SqlDbType.UniqueIdentifier)
        {
            Value = snapshot.Job.ParentJobId is { } parentJobId ? parentJobId : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@IdempotencyKeyHash", SqlDbType.Char, 64)
        {
            Value = snapshot.Idempotency?.KeyHash is { } keyHash ? keyHash : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@IdempotencyRequestHash", SqlDbType.Char, 64)
        {
            Value = snapshot.Idempotency?.RequestHash is { } requestHash ? requestHash : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@DecisionIdempotencyKeyHash", SqlDbType.Char, 64)
        {
            Value = snapshot.DecisionIdempotency?.KeyHash is { } decisionKeyHash ? decisionKeyHash : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@DecisionIdempotencyRequestHash", SqlDbType.Char, 64)
        {
            Value = snapshot.DecisionIdempotency?.RequestHash is { } decisionRequestHash ? decisionRequestHash : DBNull.Value
        });
    }

    private AgentDeploymentRouteIdentity DeploymentRoute =>
        _deploymentRoute ?? throw new InvalidOperationException(
            "A route-agnostic read-only SQL agent job store cannot create or claim jobs.");

    private void EnsureWritable()
    {
        if (_readOnly)
            throw new InvalidOperationException(
                "A route-agnostic read-only SQL agent job store cannot mutate durable jobs or leases.");
    }

    private static void AddDeploymentRouteParameters(
        SqlCommand command,
        AgentDeploymentRouteIdentity? deploymentRoute)
    {
        command.Parameters.Add(new SqlParameter("@DeploymentRouteSchemaVersion", SqlDbType.SmallInt)
        {
            Value = deploymentRoute is null ? DBNull.Value : deploymentRoute.SchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@DeploymentRouteSha256", SqlDbType.Char, 64)
        {
            Value = deploymentRoute is null ? DBNull.Value : deploymentRoute.Sha256
        });
    }

    private static void AddJobId(SqlCommand command, Guid jobId) =>
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });

    private static void AddOwner(SqlCommand command, AgentResourceOwner owner)
    {
        command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64)
        {
            Value = owner.TenantIdSha256
        });
        command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64)
        {
            Value = owner.PrincipalIdSha256
        });
    }

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await SqlAgentJobConnectionLifecycle.OpenAsync(connection, cancellationToken);
        return connection;
    }

    private static async Task TryRollbackAsync(SqlTransaction transaction)
    {
        try
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // XACT_ABORT or a broken connection may already have rolled the transaction back.
        }
        catch (SqlException)
        {
            // Preserve the original persistence exception.
        }
    }

    private sealed record ColumnSpecification(
        string Table,
        string Column,
        string Type,
        short MaxLength,
        byte Scale,
        bool Nullable,
        string? Collation = null)
    {
        public string Description =>
            $"{Type}{(Type.Equals("nvarchar", StringComparison.OrdinalIgnoreCase) || Type.Equals("char", StringComparison.OrdinalIgnoreCase) ? $"({(MaxLength == -1 ? "max" : Type.Equals("nvarchar", StringComparison.OrdinalIgnoreCase) ? MaxLength / 2 : MaxLength)})" : string.Empty)}" +
            $"{(Type.Equals("datetimeoffset", StringComparison.OrdinalIgnoreCase) ? $"({Scale})" : string.Empty)} " +
            (Nullable ? "NULL" : "NOT NULL") +
            (Collation is null ? string.Empty : $" COLLATE {Collation}");

        public bool Matches(ColumnSpecification actual) =>
            Type.Equals(actual.Type, StringComparison.OrdinalIgnoreCase) &&
            MaxLength == actual.MaxLength &&
            (!Type.Equals("datetimeoffset", StringComparison.OrdinalIgnoreCase) || Scale == actual.Scale) &&
            Nullable == actual.Nullable &&
            (Collation is null || Collation.Equals(actual.Collation, StringComparison.OrdinalIgnoreCase));
    }
}

