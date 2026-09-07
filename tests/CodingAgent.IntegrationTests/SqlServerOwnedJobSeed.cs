using System.Data;
using CodingAgent.Api.Journal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

// Test-only insert. The caller must choose an owner; production defaults and constraints stay unchanged.
internal static class SqlServerOwnedJobSeed
{
    internal static SqlCommand CreateCommand(
        ActionJournalLease lease,
        AgentResourceOwner owner,
        int commandTimeoutSeconds,
        TimeSpan? leaseDuration = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(commandTimeoutSeconds);
        var milliseconds = leaseDuration is { } duration ? checked((int)duration.TotalMilliseconds) : (int?)null;
        var expiry = milliseconds.HasValue
            ? "DATEADD(millisecond, @LeaseMilliseconds, SYSUTCDATETIME())"
            : "DATEADD(minute, 5, SYSUTCDATETIME())";
        var command = new SqlCommand
        {
            CommandTimeout = commandTimeoutSeconds,
            CommandText = $$"""
                INSERT agent.AgentJobs
                (
                    JobId, TenantIdSha256, PrincipalIdSha256,
                    Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                    LeaseOwner, LeaseExpiresAt, FencingToken, IdempotencyKeyHash, IdempotencyRequestHash
                )
                VALUES
                (
                    @JobId, @TenantIdSha256, @PrincipalIdSha256,
                    1, N'{"attempt":1}', SYSUTCDATETIME(), SYSUTCDATETIME(), 0,
                    @LeaseOwner, {{expiry}}, @FencingToken, NULL, NULL
                );
                """
        };
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64) { Value = owner.TenantIdSha256 });
        command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64) { Value = owner.PrincipalIdSha256 });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = lease.LeaseOwner });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
        if (milliseconds.HasValue)
            command.Parameters.Add(new SqlParameter("@LeaseMilliseconds", SqlDbType.Int) { Value = milliseconds.Value });
        return command;
    }

    internal static async Task InsertLeasedJobAsync(
        string connectionString,
        ActionJournalLease lease,
        AgentResourceOwner owner,
        int commandTimeoutSeconds,
        TimeSpan? leaseDuration = null)
    {
        await using var command = CreateCommand(lease, owner, commandTimeoutSeconds, leaseDuration);
        await using var connection = new SqlConnection(connectionString);
        command.Connection = connection;
        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }
}
