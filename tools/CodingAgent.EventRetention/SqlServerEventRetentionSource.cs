using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.EventRetention;

internal sealed class SqlServerEventRetentionSource : IEventRetentionSource
{
    private const byte SucceededStatus = (byte)AgentJobStatus.Succeeded;
    private const byte FailedStatus = (byte)AgentJobStatus.Failed;
    private const byte CancelledStatus = (byte)AgentJobStatus.Cancelled;

    private readonly string _connectionString;
    private readonly int _timeoutSeconds;
    private readonly SqlServerAgentJobStore _store;
    private readonly JsonSerializerOptions _jsonOptions = EventRetentionJson.CreatePersistenceOptions();

    public SqlServerEventRetentionSource(string connectionString, int timeoutSeconds)
    {
        _timeoutSeconds = timeoutSeconds;
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString)
            {
                ApplicationIntent = ApplicationIntent.ReadOnly,
                ApplicationName = "CodingAgent.EventRetention"
            };
        }
        catch (ArgumentException exception)
        {
            throw new EventRetentionSourceException(
                "The SQL connection string from the configured environment variable is invalid.",
                exception);
        }

        _connectionString = builder.ConnectionString;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = _connectionString,
                ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
            })
            .Build();
        var legacyStore = new FileAgentJobStore(
            Path.Combine(Path.GetTempPath(), "coding-agent-event-retention-unused"),
            NullLogger<FileAgentJobStore>.Instance);
        _store = SqlServerAgentJobStore.CreateReadOnly(
            configuration,
            legacyStore,
            NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentJobOptions { MaxEventsPerJob = 1 });
    }

    public string ProviderName => "SqlServer";
    public string EligibilityTimestampSource => "agent.AgentJobs.UpdatedAt";

    public IReadOnlyList<string> Limitations { get; } =
    [
        "ApplicationIntent=ReadOnly is a routing hint, not an authorization boundary; the SQL identity must be SELECT-only and have the schema visibility required for validation.",
        "The plan compares two discoveries and samples bounded trajectories, but only a database snapshot or quiescent source can provide transaction-wide consistency.",
        "This tool never archives, deletes, truncates, updates, or restores Job/Event data; an approved execution workflow remains required."
    ];

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _store.InitializeAsync(cancellationToken);
        }
        catch (SqlException exception)
        {
            throw new EventRetentionSourceException(
                $"SQL retention source initialization failed (error {exception.Number}).",
                exception);
        }
    }

    public async Task<RetentionDiscovery> DiscoverAsync(
        DateTimeOffset cutoffUtc,
        int sampleJobs,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = _timeoutSeconds;
            command.CommandText = """
                SELECT
                    COUNT_BIG(*) AS TotalJobs,
                    COALESCE(SUM(CASE WHEN Status IN (@Succeeded, @Failed, @Cancelled) THEN CONVERT(bigint, 1) ELSE CONVERT(bigint, 0) END), 0) AS TerminalJobs
                FROM agent.AgentJobs;

                SELECT
                    COUNT_BIG(*) AS TotalEvents,
                    COALESCE(SUM(CONVERT(bigint, DATALENGTH(Payload))), 0) AS EventPayloadBytes
                FROM agent.AgentJobEvents;

                ;WITH EventSummary AS
                (
                    SELECT
                        JobId,
                        COUNT_BIG(*) AS EventCount,
                        COALESCE(SUM(CONVERT(bigint, DATALENGTH(Payload))), 0) AS EventPayloadBytes,
                        COALESCE(MIN(Sequence), 0) AS MinimumSequence,
                        COALESCE(MAX(Sequence), 0) AS MaximumSequence
                    FROM agent.AgentJobEvents
                    GROUP BY JobId
                )
                SELECT
                    job.JobId,
                    job.Status,
                    job.UpdatedAt,
                    job.Payload,
                    COALESCE(summary.EventCount, 0) AS EventCount,
                    COALESCE(summary.EventPayloadBytes, 0) AS EventPayloadBytes,
                    COALESCE(summary.MinimumSequence, 0) AS MinimumSequence,
                    COALESCE(summary.MaximumSequence, 0) AS MaximumSequence
                FROM agent.AgentJobs AS job
                LEFT JOIN EventSummary AS summary ON summary.JobId = job.JobId
                WHERE job.Status IN (@Succeeded, @Failed, @Cancelled)
                ORDER BY job.JobId;
                """;
            AddTerminalStatusParameters(command);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new EventRetentionSourceException("SQL Server did not return the Job aggregate row.");
            var totalJobs = reader.GetInt64(0);
            var terminalJobs = reader.GetInt64(1);

            if (!await reader.NextResultAsync(cancellationToken) || !await reader.ReadAsync(cancellationToken))
                throw new EventRetentionSourceException("SQL Server did not return the Event aggregate row.");
            var totalEvents = reader.GetInt64(0);
            var eventPayloadBytes = reader.GetInt64(1);

            if (!await reader.NextResultAsync(cancellationToken))
                throw new EventRetentionSourceException("SQL Server did not return terminal Job rows.");

            long eligibleJobs = 0;
            long eligibleEvents = 0;
            long eligibleEventPayloadBytes = 0;
            long succeededJobs = 0;
            long failedJobs = 0;
            long cancelledJobs = 0;
            long tooRecentTerminalJobs = 0;
            long sequenceSummaryMismatches = 0;
            long lastSequenceMismatches = 0;
            var malformedJobs = 0;
            var eligibleCandidates = new List<RetentionCandidate>();
            using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendLong(fingerprint, totalJobs);
            AppendLong(fingerprint, terminalJobs);
            AppendLong(fingerprint, totalEvents);
            AppendLong(fingerprint, eventPayloadBytes);

            while (await reader.ReadAsync(cancellationToken))
            {
                var jobId = reader.GetGuid(0);
                var status = (AgentJobStatus)reader.GetByte(1);
                var updatedAt = reader.GetFieldValue<DateTimeOffset>(2);
                var payload = reader.GetString(3);
                var eventCount = reader.GetInt64(4);
                var candidatePayloadBytes = reader.GetInt64(5);
                var minimumSequence = reader.GetInt64(6);
                var maximumSequence = reader.GetInt64(7);
                var payloadBytes = System.Text.Encoding.UTF8.GetBytes(payload);
                var payloadDigest = FileEventRetentionSource.ComputeSha256Hex(payloadBytes);

                FileEventRetentionSource.AppendFingerprintPart(fingerprint, jobId.ToString("N"));
                AppendLong(fingerprint, (long)status);
                AppendLong(fingerprint, updatedAt.UtcTicks);
                AppendLong(fingerprint, eventCount);
                AppendLong(fingerprint, candidatePayloadBytes);
                AppendLong(fingerprint, minimumSequence);
                AppendLong(fingerprint, maximumSequence);
                FileEventRetentionSource.AppendFingerprintPart(fingerprint, payloadDigest);

                if (updatedAt >= cutoffUtc)
                {
                    tooRecentTerminalJobs++;
                    continue;
                }

                eligibleJobs++;
                eligibleEvents += eventCount;
                eligibleEventPayloadBytes += candidatePayloadBytes;
                switch (status)
                {
                    case AgentJobStatus.Succeeded:
                        succeededJobs++;
                        break;
                    case AgentJobStatus.Failed:
                        failedJobs++;
                        break;
                    case AgentJobStatus.Cancelled:
                        cancelledJobs++;
                        break;
                }

                if (!HasContiguousAggregate(eventCount, minimumSequence, maximumSequence))
                    sequenceSummaryMismatches++;

                AgentRunJob? job;
                try
                {
                    job = JsonSerializer.Deserialize<AgentRunJob>(payload, _jsonOptions);
                }
                catch (JsonException)
                {
                    malformedJobs++;
                    continue;
                }
                if (job is null || job.JobId != jobId || job.Status != status || !job.IsTerminal)
                {
                    malformedJobs++;
                    continue;
                }
                if (job.LastEventSequence != maximumSequence)
                    lastSequenceMismatches++;

                eligibleCandidates.Add(new RetentionCandidate(
                    jobId,
                    status,
                    updatedAt,
                    eventCount,
                    candidatePayloadBytes,
                    minimumSequence,
                    maximumSequence,
                    job.LastEventSequence,
                    payloadDigest));
            }

            var dataset = new EventRetentionDataset(
                totalJobs,
                totalJobs - terminalJobs,
                terminalJobs,
                totalEvents,
                eventPayloadBytes,
                null);
            var candidates = new EventRetentionCandidateSummary(
                eligibleJobs,
                eligibleEvents,
                eligibleEventPayloadBytes,
                succeededJobs,
                failedJobs,
                cancelledJobs,
                tooRecentTerminalJobs,
                0);
            var issues = new RetentionDiscoveryIssues(
                0,
                malformedJobs,
                sequenceSummaryMismatches,
                lastSequenceMismatches,
                0);
            return new RetentionDiscovery(
                dataset,
                candidates,
                FileEventRetentionSource.SelectSamples(eligibleCandidates, sampleJobs),
                eligibleCandidates.Select(FileEventRetentionSource.ToMembershipCandidate).ToArray(),
                Convert.ToHexString(fingerprint.GetHashAndReset()),
                issues);
        }
        catch (SqlException exception)
        {
            throw new EventRetentionSourceException(
                $"SQL retention discovery failed (error {exception.Number}).",
                exception);
        }
    }

    public async Task<RetentionJobObservation?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = _timeoutSeconds;
            command.CommandText = """
                SELECT Status, UpdatedAt, Payload
                FROM agent.AgentJobs
                WHERE JobId = @JobId;
                """;
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;

            var status = (AgentJobStatus)reader.GetByte(0);
            var updatedAt = reader.GetFieldValue<DateTimeOffset>(1);
            var payload = reader.GetString(2);
            var job = JsonSerializer.Deserialize<AgentRunJob>(payload, _jsonOptions)
                ?? throw new EventRetentionSourceException("A sampled SQL Job payload is empty.");
            if (job.JobId != jobId || job.Status != status)
                throw new EventRetentionSourceException("A sampled SQL Job payload has inconsistent identity or status.");
            return new RetentionJobObservation(
                status,
                updatedAt,
                job.LastEventSequence,
                FileEventRetentionSource.ComputeSha256Hex(System.Text.Encoding.UTF8.GetBytes(payload)));
        }
        catch (JsonException exception)
        {
            throw new EventRetentionSourceException("A sampled SQL Job payload contains invalid JSON.", exception);
        }
        catch (SqlException exception)
        {
            throw new EventRetentionSourceException(
                $"SQL retention Job read failed (error {exception.Number}).",
                exception);
        }
    }

    public async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _store.LoadEventPageAsync(jobId, afterSequence, maxCount, cancellationToken);
        }
        catch (SqlException exception)
        {
            throw new EventRetentionSourceException(
                $"SQL retention Event read failed (error {exception.Number}).",
                exception);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static bool HasContiguousAggregate(long eventCount, long minimumSequence, long maximumSequence) =>
        eventCount == 0
            ? minimumSequence == 0 && maximumSequence == 0
            : minimumSequence == 1 && maximumSequence == eventCount;

    private static void AddTerminalStatusParameters(SqlCommand command)
    {
        command.Parameters.Add(new SqlParameter("@Succeeded", SqlDbType.TinyInt) { Value = SucceededStatus });
        command.Parameters.Add(new SqlParameter("@Failed", SqlDbType.TinyInt) { Value = FailedStatus });
        command.Parameters.Add(new SqlParameter("@Cancelled", SqlDbType.TinyInt) { Value = CancelledStatus });
    }

    private static void AppendLong(IncrementalHash hash, long value) =>
        hash.AppendData(BitConverter.GetBytes(value));
}
