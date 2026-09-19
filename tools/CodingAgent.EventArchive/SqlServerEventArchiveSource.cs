using System.Data;
using System.Text.Json;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.EventArchive;

internal sealed class SqlServerEventArchiveSource : IEventArchiveSource
{
    private const byte SucceededStatus = (byte)AgentJobStatus.Succeeded;
    private const byte FailedStatus = (byte)AgentJobStatus.Failed;
    private const byte CancelledStatus = (byte)AgentJobStatus.Cancelled;

    private readonly string _connectionString;
    private readonly int _timeoutSeconds;
    private readonly JsonSerializerOptions _jsonOptions = EventArchiveJson.CreatePersistenceOptions();

    public SqlServerEventArchiveSource(string connectionString, int timeoutSeconds)
    {
        _timeoutSeconds = timeoutSeconds;
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                ApplicationIntent = ApplicationIntent.ReadOnly,
                ApplicationName = "CodingAgent.EventArchive"
            };
            _connectionString = builder.ConnectionString;
        }
        catch (ArgumentException exception)
        {
            throw new EventArchiveReadWriteException(
                "The SQL connection string from the configured environment variable is invalid.",
                exception);
        }
    }

    public string ProviderName => "SqlServer";
    public string EligibilityTimestampSource => "agent.AgentJobs.UpdatedAt";
    public IReadOnlyList<string> Limitations { get; } =
    [
        "SQL archive eligibility uses agent.AgentJobs.UpdatedAt, which is intentionally more conservative than File Job Store CompletedAt.",
        "The SQL identity is required to have SELECT and no INSERT/UPDATE/DELETE permission on AgentJobs or AgentJobEvents; ApplicationIntent=ReadOnly alone is not an authorization boundary.",
        "The source is read twice and compared exactly, but only a database snapshot or quiescent source provides transaction-wide consistency across the complete batch."
    ];

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = _timeoutSeconds;
            command.CommandText = """
                SELECT
                    COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'SELECT'), 0),
                    COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'SELECT'), 0),
                    COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'INSERT'), 0),
                    COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'UPDATE'), 0),
                    COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobs', N'OBJECT', N'DELETE'), 0),
                    COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'INSERT'), 0),
                    COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'UPDATE'), 0),
                    COALESCE(HAS_PERMS_BY_NAME(N'agent.AgentJobEvents', N'OBJECT', N'DELETE'), 0);

                SELECT TOP (0)
                    JobId, Status, UpdatedAt, Payload, CancellationRequested,
                    IdempotencyKeyHash, IdempotencyRequestHash,
                    TenantIdSha256, PrincipalIdSha256
                FROM agent.AgentJobs;

                SELECT TOP (0) JobId, Sequence, Payload
                FROM agent.AgentJobEvents;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new EventArchiveIntegrityException("SQL archive permission inspection returned no result.");
            if (reader.GetInt32(0) != 1 || reader.GetInt32(1) != 1)
                throw new EventArchiveIntegrityException("The SQL archive identity lacks required SELECT permission.");
            for (var index = 2; index < 8; index++)
            {
                if (reader.GetInt32(index) == 1)
                    throw new EventArchiveIntegrityException(
                        "The SQL archive identity has mutation permission; a SELECT-only identity is required.");
            }
        }
        catch (SqlException exception)
        {
            throw new EventArchiveReadWriteException(
                $"SQL archive source initialization failed (error {exception.Number}).",
                exception);
        }
    }

    public async Task<IReadOnlyList<EventArchiveCandidate>> DiscoverAsync(
        DateTimeOffset? fromUtc,
        DateTimeOffset cutoffUtc,
        int maxJobs,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = _timeoutSeconds;
            command.CommandText = """
                WITH EventSummary AS
                (
                    SELECT
                        JobId,
                        COUNT_BIG(*) AS EventCount,
                        MIN(Sequence) AS MinimumSequence,
                        MAX(Sequence) AS MaximumSequence
                    FROM agent.AgentJobEvents
                    GROUP BY JobId
                )
                SELECT TOP (@Take)
                    job.JobId,
                    job.Status,
                    job.UpdatedAt,
                    job.Payload,
                    job.CancellationRequested,
                    job.IdempotencyKeyHash,
                    job.IdempotencyRequestHash,
                    job.TenantIdSha256,
                    job.PrincipalIdSha256,
                    COALESCE(summary.EventCount, 0) AS EventCount,
                    COALESCE(summary.MinimumSequence, 0) AS MinimumSequence,
                    COALESCE(summary.MaximumSequence, 0) AS MaximumSequence
                FROM agent.AgentJobs AS job
                LEFT JOIN EventSummary AS summary ON summary.JobId = job.JobId
                WHERE job.Status IN (@Succeeded, @Failed, @Cancelled)
                  AND job.UpdatedAt < @CutoffUtc
                  AND (@FromUtc IS NULL OR job.UpdatedAt >= @FromUtc)
                ORDER BY job.UpdatedAt, job.JobId;
                """;
            command.Parameters.Add(new SqlParameter("@Take", SqlDbType.Int) { Value = checked(maxJobs + 1) });
            command.Parameters.Add(new SqlParameter("@CutoffUtc", SqlDbType.DateTimeOffset) { Value = cutoffUtc });
            command.Parameters.Add(new SqlParameter("@FromUtc", SqlDbType.DateTimeOffset)
            {
                Value = fromUtc.HasValue ? fromUtc.Value : DBNull.Value
            });
            AddTerminalStatusParameters(command);

            var candidates = new List<EventArchiveCandidate>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var snapshot = ReadSnapshotRow(reader, out var eligibilityTimestamp);
                var candidate = EventArchiveSourceValidation.CreateCandidate(snapshot, eligibilityTimestamp);
                var eventCount = reader.GetInt64(9);
                var minimumSequence = reader.GetInt64(10);
                var maximumSequence = reader.GetInt64(11);
                candidate = candidate with
                {
                    EventCount = eventCount,
                    MinimumSequence = minimumSequence,
                    MaximumSequence = maximumSequence
                };
                ValidateAggregate(candidate);
                candidates.Add(candidate);
            }
            if (candidates.Count > maxJobs)
                throw new EventArchiveIntegrityException(
                    $"The archive window contains more than the configured {maxJobs} Job batch limit.");
            return candidates;
        }
        catch (JsonException exception)
        {
            throw new EventArchiveIntegrityException("A SQL Job payload contains invalid JSON.", exception);
        }
        catch (SqlException exception)
        {
            throw new EventArchiveReadWriteException(
                $"SQL archive discovery failed (error {exception.Number}).",
                exception);
        }
    }

    public async Task<EventArchiveJobObservation?> LoadCompleteJobAsync(
        EventArchiveCandidate candidate,
        int pageSize,
        int maxEventsPerJob,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            AgentJobSnapshot snapshot;
            DateTimeOffset eligibilityTimestamp;
            await using (var command = connection.CreateCommand())
            {
                command.CommandTimeout = _timeoutSeconds;
                command.CommandText = """
                    SELECT
                        JobId, Status, UpdatedAt, Payload, CancellationRequested,
                        IdempotencyKeyHash, IdempotencyRequestHash,
                        TenantIdSha256, PrincipalIdSha256
                    FROM agent.AgentJobs
                    WHERE JobId = @JobId;
                    """;
                AddJobId(command, candidate.JobId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                snapshot = ReadSnapshotRow(reader, out eligibilityTimestamp);
            }

            var current = EventArchiveSourceValidation.CreateCandidate(snapshot, eligibilityTimestamp) with
            {
                EventCount = candidate.EventCount,
                MinimumSequence = candidate.MinimumSequence,
                MaximumSequence = candidate.MaximumSequence
            };
            EventArchiveSourceValidation.EnsureCandidateUnchanged(candidate, current);
            if (candidate.EventCount > maxEventsPerJob)
                throw new EventArchiveIntegrityException(
                    $"An archive candidate exceeds the configured {maxEventsPerJob} Event per Job limit.");

            var events = new List<AgentJobEvent>((int)Math.Min(candidate.EventCount, int.MaxValue));
            long cursor = 0;
            while (events.Count < maxEventsPerJob)
            {
                var remaining = maxEventsPerJob - events.Count;
                var requested = Math.Min(pageSize, remaining);
                var page = await LoadEventPageAsync(
                    connection,
                    candidate.JobId,
                    cursor,
                    requested,
                    cancellationToken);
                if (page.Count == 0) break;
                if (page.Count > requested)
                    throw new EventArchiveIntegrityException("A SQL Event page exceeded its requested size.");
                var maximumSequence = page.Max(item => item.Sequence);
                if (maximumSequence <= cursor)
                    throw new EventArchiveIntegrityException("A SQL Event page did not advance its cursor.");
                events.AddRange(page);
                cursor = maximumSequence;
            }
            if (events.Count == maxEventsPerJob)
            {
                var probe = await LoadEventPageAsync(
                    connection,
                    candidate.JobId,
                    cursor,
                    1,
                    cancellationToken);
                if (probe.Count > 0)
                    throw new EventArchiveIntegrityException(
                        $"An archive candidate exceeds the configured {maxEventsPerJob} Event per Job limit.");
            }
            return new EventArchiveJobObservation(
                eligibilityTimestamp,
                snapshot with { Events = events });
        }
        catch (JsonException exception)
        {
            throw new EventArchiveIntegrityException("A SQL Job or Event payload contains invalid JSON.", exception);
        }
        catch (SqlException exception)
        {
            throw new EventArchiveReadWriteException(
                $"SQL archive Job/Event read failed (error {exception.Number}).",
                exception);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        SqlConnection connection,
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken)
    {
        var events = new List<AgentJobEvent>();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = _timeoutSeconds;
        command.CommandText = """
            SELECT TOP (@MaxCount) Sequence, Payload
            FROM agent.AgentJobEvents
            WHERE JobId = @JobId AND Sequence > @AfterSequence
            ORDER BY Sequence;
            """;
        AddJobId(command, jobId);
        command.Parameters.Add(new SqlParameter("@AfterSequence", SqlDbType.BigInt) { Value = afterSequence });
        command.Parameters.Add(new SqlParameter("@MaxCount", SqlDbType.Int) { Value = maxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var sequence = reader.GetInt64(0);
            var jobEvent = JsonSerializer.Deserialize<AgentJobEvent>(reader.GetString(1), _jsonOptions)
                ?? throw new EventArchiveIntegrityException("A SQL Event payload is empty.");
            if (jobEvent.JobId != jobId || jobEvent.Sequence != sequence)
                throw new EventArchiveIntegrityException("A SQL Event payload has inconsistent identity or sequence.");
            events.Add(jobEvent);
        }
        return events;
    }

    private AgentJobSnapshot ReadSnapshotRow(SqlDataReader reader, out DateTimeOffset eligibilityTimestamp)
    {
        var jobId = reader.GetGuid(0);
        var statusValue = reader.GetByte(1);
        if (!Enum.IsDefined(typeof(AgentJobStatus), (int)statusValue))
            throw new EventArchiveIntegrityException("A SQL Job row contains an invalid status.");
        var status = (AgentJobStatus)statusValue;
        eligibilityTimestamp = reader.GetFieldValue<DateTimeOffset>(2);
        var job = JsonSerializer.Deserialize<AgentRunJob>(reader.GetString(3), _jsonOptions)
            ?? throw new EventArchiveIntegrityException("A SQL Job payload is empty.");
        var cancellationRequested = reader.GetBoolean(4);
        if (job.JobId != jobId || job.Status != status || job.CancellationRequested != cancellationRequested)
            throw new EventArchiveIntegrityException("A SQL Job payload is inconsistent with authoritative columns.");
        var idempotency = ReadIdempotency(reader, 5, 6);
        if (reader.IsDBNull(7) || reader.IsDBNull(8))
            throw new EventArchiveIntegrityException("A SQL Job row contains incomplete owner metadata.");
        AgentResourceOwner owner;
        try
        {
            owner = new AgentResourceOwner(reader.GetString(7), reader.GetString(8));
        }
        catch (ArgumentException exception)
        {
            throw new EventArchiveIntegrityException("A SQL Job row contains malformed owner metadata.", exception);
        }
        return new AgentJobSnapshot(job, [])
        {
            Idempotency = idempotency,
            Owner = owner
        };
    }

    private static AgentJobIdempotency? ReadIdempotency(SqlDataReader reader, int keyOrdinal, int requestOrdinal)
    {
        var hasKey = !reader.IsDBNull(keyOrdinal);
        var hasRequest = !reader.IsDBNull(requestOrdinal);
        if (hasKey != hasRequest)
            throw new EventArchiveIntegrityException("A SQL Job row contains partial idempotency metadata.");
        if (!hasKey) return null;
        var key = reader.GetString(keyOrdinal);
        var request = reader.GetString(requestOrdinal);
        if (!IsSha256Hex(key) || !IsSha256Hex(request))
            throw new EventArchiveIntegrityException("A SQL Job row contains malformed idempotency metadata.");
        return new AgentJobIdempotency(key, request);
    }

    private static void ValidateAggregate(EventArchiveCandidate candidate)
    {
        if (candidate.EventCount < 0 || candidate.MinimumSequence < 0 || candidate.MaximumSequence < 0)
            throw new EventArchiveIntegrityException("A SQL Event aggregate contains negative values.");
        var contiguous = candidate.EventCount == 0
            ? candidate.MinimumSequence == 0 && candidate.MaximumSequence == 0 && candidate.LastEventSequence == 0
            : candidate.MinimumSequence == 1 &&
              candidate.MaximumSequence == candidate.EventCount &&
              candidate.LastEventSequence == candidate.EventCount;
        if (!contiguous)
            throw new EventArchiveIntegrityException("A SQL archive candidate has a non-contiguous Event aggregate.");
    }

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static void AddTerminalStatusParameters(SqlCommand command)
    {
        command.Parameters.Add(new SqlParameter("@Succeeded", SqlDbType.TinyInt) { Value = SucceededStatus });
        command.Parameters.Add(new SqlParameter("@Failed", SqlDbType.TinyInt) { Value = FailedStatus });
        command.Parameters.Add(new SqlParameter("@Cancelled", SqlDbType.TinyInt) { Value = CancelledStatus });
    }

    private static void AddJobId(SqlCommand command, Guid jobId) =>
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });

    private static bool IsSha256Hex(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
