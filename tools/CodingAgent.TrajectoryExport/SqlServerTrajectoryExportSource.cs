using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.TrajectoryExport;

internal sealed class SqlServerTrajectoryExportSource : ITrajectoryExportSource
{
    private readonly SqlServerAgentJobStore _store;

    public SqlServerTrajectoryExportSource(string connectionString)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString)
            {
                ApplicationIntent = ApplicationIntent.ReadOnly,
                ApplicationName = "CodingAgent.TrajectoryExport"
            };
        }
        catch (ArgumentException exception)
        {
            throw new TrajectorySourceException(
                "The SQL connection string from the configured environment variable is invalid.",
                exception);
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = builder.ConnectionString,
                ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
            })
            .Build();
        var legacyStore = new FileAgentJobStore(
            Path.Combine(Path.GetTempPath(), "coding-agent-trajectory-export-unused"),
            NullLogger<FileAgentJobStore>.Instance);
        _store = SqlServerAgentJobStore.CreateReadOnly(
            configuration,
            legacyStore,
            NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentJobOptions { MaxEventsPerJob = 1 });
    }

    public string ProviderName => "SqlServer";

    public IReadOnlyList<string> Limitations { get; } =
    [
        "ApplicationIntent=ReadOnly is an additional routing hint, not an authorization boundary; the SQL identity must have SELECT-only permissions.",
        "A terminal job is re-read after paging to detect concurrent source changes, but only a database snapshot or quiescent source can provide transaction-wide consistency.",
        "The artifact deliberately excludes raw prompts, messages, patches, paths, command lines, output, failure text, and durable identifiers."
    ];

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _store.InitializeAsync(cancellationToken);
        }
        catch (SqlException exception)
        {
            throw new TrajectorySourceException(
                $"SQL trajectory source initialization failed (error {exception.Number}).",
                exception);
        }
    }

    public async Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            return await _store.LoadJobAsync(jobId, cancellationToken);
        }
        catch (SqlException exception)
        {
            throw new TrajectorySourceException(
                $"SQL trajectory job read failed (error {exception.Number}).",
                exception);
        }
    }

    public async Task<IReadOnlyList<CodingAgent.Domain.Models.AgentJobEvent>> LoadEventPageAsync(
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
            throw new TrajectorySourceException(
                $"SQL trajectory event read failed (error {exception.Number}).",
                exception);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
