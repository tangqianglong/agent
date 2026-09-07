using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.EventBenchmarks;

internal sealed class SqlServerEventBenchmarkSource : IEventBenchmarkSource
{
    private static readonly JsonSerializerOptions JobJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _connectionString;
    private readonly int _timeoutSeconds;
    private readonly SqlServerAgentJobStore _store;

    public SqlServerEventBenchmarkSource(
        string connectionString,
        int timeoutSeconds,
        int maxEventsPerJob)
    {
        _connectionString = connectionString;
        _timeoutSeconds = timeoutSeconds;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = connectionString,
                ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
            })
            .Build();
        var legacyStore = new FileAgentJobStore(
            Path.Combine(Path.GetTempPath(), "coding-agent-event-benchmark-readonly"),
            NullLogger<FileAgentJobStore>.Instance);
        _store = SqlServerAgentJobStore.CreateReadOnly(
            configuration,
            legacyStore,
            NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentJobOptions { MaxEventsPerJob = maxEventsPerJob });
    }

    public string ProviderName => "SqlServer";

    public IReadOnlyList<string> Limitations { get; } =
    [
        "The benchmark is read-only and does not measure event persist latency.",
        "eventPayloadBytes uses DATALENGTH(Payload) and excludes table, index, transaction-log, backup, and reserved-page overhead.",
        "Timing includes SQL execution, network transport, JSON deserialization, process scheduling, and benchmark harness overhead.",
        "Run against a representative isolated replica or approved benchmark database; local results do not constitute multi-node production acceptance."
    ];

    public Task InitializeAsync(CancellationToken cancellationToken) =>
        _store.InitializeAsync(cancellationToken);

    public async Task<EventBenchmarkDiscovery> DiscoverAsync(
        int jobLimit,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = _timeoutSeconds;
        command.CommandText = """
            SELECT
                COUNT_BIG(*) AS TotalJobs,
                COALESCE(SUM(CASE WHEN Status IN (@Succeeded, @Failed, @Cancelled) THEN CONVERT(bigint, 0) ELSE CONVERT(bigint, 1) END), 0) AS ActiveJobs,
                COALESCE(SUM(CASE WHEN Status IN (@Succeeded, @Failed, @Cancelled) THEN CONVERT(bigint, 1) ELSE CONVERT(bigint, 0) END), 0) AS TerminalJobs
            FROM agent.AgentJobs;

            SELECT
                COUNT_BIG(*) AS TotalEvents,
                COALESCE(SUM(CONVERT(bigint, DATALENGTH(Payload))), 0) AS EventPayloadBytes
            FROM agent.AgentJobEvents;

            WITH EventCounts AS
            (
                SELECT
                    JobId,
                    COUNT_BIG(*) AS EventCount
                FROM agent.AgentJobEvents
                GROUP BY JobId
            )
            SELECT TOP (@JobLimit)
                job.JobId,
                job.Payload,
                eventCount.EventCount
            FROM EventCounts AS eventCount
            INNER JOIN agent.AgentJobs AS job ON job.JobId = eventCount.JobId
            ORDER BY eventCount.EventCount DESC, job.JobId;
            """;
        command.Parameters.Add(new SqlParameter("@JobLimit", SqlDbType.Int) { Value = jobLimit });
        command.Parameters.Add(new SqlParameter("@Succeeded", SqlDbType.TinyInt) { Value = (byte)AgentJobStatus.Succeeded });
        command.Parameters.Add(new SqlParameter("@Failed", SqlDbType.TinyInt) { Value = (byte)AgentJobStatus.Failed });
        command.Parameters.Add(new SqlParameter("@Cancelled", SqlDbType.TinyInt) { Value = (byte)AgentJobStatus.Cancelled });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("SQL Server did not return the job aggregate row.");
        var totalJobs = reader.GetInt64(0);
        var activeJobs = reader.GetInt64(1);
        var terminalJobs = reader.GetInt64(2);

        if (!await reader.NextResultAsync(cancellationToken) || !await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("SQL Server did not return the event aggregate row.");
        var totalEvents = reader.GetInt64(0);
        var eventPayloadBytes = reader.GetInt64(1);

        var trajectories = new List<EventBenchmarkTrajectory>();
        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var jobId = reader.GetGuid(0);
                var job = JsonSerializer.Deserialize<AgentRunJob>(reader.GetString(1), JobJsonOptions)
                    ?? throw new InvalidOperationException($"SQL job {jobId} has an empty payload.");
                trajectories.Add(new EventBenchmarkTrajectory(
                    jobId,
                    reader.GetInt64(2),
                    job.LastEventSequence));
            }
        }

        return new EventBenchmarkDiscovery(
            new EventBenchmarkDataset(
                totalJobs,
                activeJobs,
                terminalJobs,
                totalEvents,
                eventPayloadBytes,
                null),
            trajectories);
    }

    public async Task<StartupProjectionObservation> LoadStartupProjectionAsync(
        CancellationToken cancellationToken)
    {
        var snapshots = await _store.LoadStartupAsync(cancellationToken);
        return new StartupProjectionObservation(
            snapshots.Count,
            snapshots.Sum(snapshot => (long)snapshot.Events.Count));
    }

    public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
        Guid jobId,
        long afterSequence,
        int maxCount,
        CancellationToken cancellationToken) =>
        _store.LoadEventPageAsync(jobId, afterSequence, maxCount, cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
