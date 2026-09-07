using System.Data;
using CodingAgent.Api.Configuration;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Jobs;

public sealed class ConfigurationAgentSubmissionAdmissionStateSource(
    AgentSubmissionAdmissionOptions options) : IAgentSubmissionAdmissionStateSource
{
    public Task<AgentSubmissionAdmissionState?> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<AgentSubmissionAdmissionState?>(new(
            options.Mode,
            Version: 1,
            UpdatedAt: DateTimeOffset.UnixEpoch));
    }
}

public sealed class SqlServerAgentSubmissionAdmissionStateSource(
    IConfiguration configuration,
    AgentSubmissionAdmissionOptions options) : IAgentSubmissionAdmissionStateSource
{
    private readonly string _connectionString = configuration.GetConnectionString("CodingAgent")
        ?? throw new InvalidOperationException(
            "ConnectionStrings:CodingAgent is required for SQL submission admission control.");

    public async Task<AgentSubmissionAdmissionState?> ReadAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = options.QueryTimeoutSeconds;
        command.CommandText = """
            SELECT Mode, Version, UpdatedAt
            FROM agent.AgentSubmissionAdmissionControl
            WHERE ControlId = CAST(1 AS tinyint);
            """;
        await using var reader = await command.ExecuteReaderAsync(
            CommandBehavior.SingleRow,
            cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        if (!reader.IsDBNull(0) && !reader.IsDBNull(1) && !reader.IsDBNull(2))
        {
            return new AgentSubmissionAdmissionState(
                (AgentSubmissionAdmissionMode)reader.GetByte(0),
                reader.GetInt64(1),
                reader.GetFieldValue<DateTimeOffset>(2));
        }
        return null;
    }
}
