using System.Data;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Domain.Models;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerRootJobFixtureAdmissionTests(SqlServerAgentJobStoreDatabase database)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SharedSeed_UsesMinimalValidRootPayloadWithoutSubstitutingOwner(bool explicitDuration, bool localOwner)
    {
        var lease = Lease();
        var owner = localOwner
            ? AgentResourceOwner.LocalDevelopment
            : new AgentResourceOwner(new string('a', 64), new string('b', 64));
        using var command = SqlServerOwnedJobSeed.CreateCommand(
            lease, owner, explicitDuration ? 60 : 120, explicitDuration ? TimeSpan.FromMilliseconds(1234) : null);
        var payload = Assert.Single(Regex.Matches(command.CommandText, @"1,\s*N'(?<payload>[^']*)',\s*SYSUTCDATETIME\(\)"));
        using var document = JsonDocument.Parse(payload.Groups["payload"].Value);
        var property = Assert.Single(document.RootElement.EnumerateObject());
        Assert.Equal("attempt", property.Name);
        Assert.Equal(JsonValueKind.Number, property.Value.ValueKind);
        Assert.Equal(1, property.Value.GetInt32());
        Assert.False(document.RootElement.TryGetProperty("parentJobId", out _));
        Assert.Equal(owner.TenantIdSha256, command.Parameters["@TenantIdSha256"].Value);
        Assert.Equal(owner.PrincipalIdSha256, command.Parameters["@PrincipalIdSha256"].Value);
        Assert.Equal(lease.LeaseOwner, command.Parameters["@LeaseOwner"].Value);
        Assert.DoesNotContain(lease.LeaseOwner, command.CommandText, StringComparison.Ordinal);
        Assert.Equal(explicitDuration ? 60 : 120, command.CommandTimeout);
    }

    [Theory]
    [InlineData(nameof(SqlServerSourceIntegrationJournalTests))]
    [InlineData(nameof(SqlServerDurableCommandApprovalTests))]
    [InlineData(nameof(SqlServerDeveloperSessionCheckpointStoreTests))]
    [InlineData(nameof(SqlServerWorkspaceCheckpointStoreTests))]
    [InlineData(nameof(SqlServerDeveloperSessionStepStoreTests))]
    [InlineData(nameof(SqlServerActionJournalSchemaValidatorTests))]
    public void Fixture_UsesExplicitLocalOwnerAndOriginalTimeoutWithDefaultLeaseDuration(string className)
    {
        var path = RepositoryTestPaths.GetRepositoryFile("tests", "CodingAgent.IntegrationTests", className + ".cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var type = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(), node => node.Identifier.ValueText == className);
        var method = Assert.Single(type.Members.OfType<MethodDeclarationSyntax>(), node => node.Identifier.ValueText == "InsertLeasedJobAsync");
        var call = Assert.IsType<InvocationExpressionSyntax>(method.ExpressionBody!.Expression);
        Assert.Equal("SqlServerOwnedJobSeed.InsertLeasedJobAsync", call.Expression.ToString());
        Assert.Equal(new[] { "connectionString", "lease", "AgentResourceOwner.LocalDevelopment", "120" },
            call.ArgumentList.Arguments.Select(argument => argument.Expression.ToString()));
        Assert.Equal("commandTimeoutSeconds", call.ArgumentList.Arguments[3].NameColon!.Name.Identifier.ValueText);
        Assert.Equal("Task", method.ReturnType.ToString());
    }

    [Fact]
    public void ProductionSchema_RequiresAttemptOneAndNoParentForRootInCreateAndUpgradePaths()
    {
        var schema = Compact(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var rootContract = Compact("""
            ISJSON(Payload) = 1 AND
            TRY_CONVERT(int, JSON_VALUE(Payload, N'$.attempt')) IS NOT NULL AND
            (
                (
                    ParentJobId IS NULL AND
                    JSON_VALUE(Payload, N'$.parentJobId') IS NULL AND
                    TRY_CONVERT(int, JSON_VALUE(Payload, N'$.attempt')) = 1
                ) OR
            """);
        Assert.Contains("CONSTRAINT CK_AgentJobs_RetryLineage CHECK ( " + rootContract, schema, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT CK_AgentJobs_RetryLineage CHECK ( " +
            rootContract.Replace("'", "''", StringComparison.Ordinal), schema, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE agent.AgentJobs WITH CHECK CHECK CONSTRAINT CK_AgentJobs_RetryLineage;", schema, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(nameof(SqlServerSourceIntegrationJournalTests))]
    [InlineData(nameof(SqlServerDurableCommandApprovalTests))]
    [InlineData(nameof(SqlServerDeveloperSessionCheckpointStoreTests))]
    [InlineData(nameof(SqlServerWorkspaceCheckpointStoreTests))]
    [InlineData(nameof(SqlServerDeveloperSessionStepStoreTests))]
    [InlineData(nameof(SqlServerActionJournalSchemaValidatorTests))]
    public async Task ActualFixture_PersistsOwnedRootAndRejectsInvalidLineageWithoutChangingRow(string className)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var fixtureType = typeof(SqlServerRootJobFixtureAdmissionTests).Assembly.GetType("CodingAgent.IntegrationTests." + className, throwOnError: true)!;
        var insert = fixtureType.GetMethod("InsertLeasedJobAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var lease = Lease();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var before = await ServerTimeAsync(connection);
        await Assert.IsAssignableFrom<Task>(insert.Invoke(null, [connectionString, lease]));
        var after = await ServerTimeAsync(connection);
        var original = await ReadSeedAsync(connection, lease.JobId);
        var owner = AgentResourceOwner.LocalDevelopment;
        Assert.Equal(owner.TenantIdSha256, original.Tenant);
        Assert.Equal(owner.PrincipalIdSha256, original.Principal);
        Assert.Equal((byte)1, original.Status);
        Assert.Equal("{\"attempt\":1}", original.Payload);
        Assert.False(original.CancellationRequested);
        Assert.Equal(lease.LeaseOwner, original.LeaseOwner);
        Assert.Equal(lease.FencingToken, original.FencingToken);
        Assert.Null(original.IdempotencyKeyHash);
        Assert.Null(original.IdempotencyRequestHash);
        Assert.Null(original.ParentJobId);
        Assert.InRange(original.CreatedAt, before, after);
        Assert.InRange(original.UpdatedAt, before, after);
        Assert.InRange(original.LeaseExpiresAt, before.AddMinutes(5), after.AddMinutes(5));

        string[] invalidPayloads =
        [
            "{}",
            "{\"attempt\":0}",
            "{\"attempt\":2}",
            "{\"attempt\":null}",
            "{\"attempt\":1,\"parentJobId\":\"11111111-1111-1111-1111-111111111111\"}"
        ];
        foreach (var invalidPayload in invalidPayloads)
        {
            await using var update = connection.CreateCommand();
            update.CommandTimeout = 120;
            update.CommandText = "UPDATE agent.AgentJobs SET Payload = @Payload WHERE JobId = @JobId;";
            update.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1) { Value = invalidPayload });
            update.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
            var error = await Assert.ThrowsAsync<SqlException>(() => update.ExecuteNonQueryAsync());
            Assert.Equal(547, error.Number);
            Assert.Contains("CK_AgentJobs_RetryLineage", error.Message, StringComparison.Ordinal);
            Assert.Equal(original, await ReadSeedAsync(connection, lease.JobId));
        }
    }

    private static ActionJournalLease Lease() => new(Guid.NewGuid(), "worker']; DROP TABLE agent.AgentJobs;--", 7, "worker/v1", "orchestrator/v1");
    private static string Compact(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    private static async Task<DateTimeOffset> ServerTimeAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');";
        return Assert.IsType<DateTimeOffset>(await command.ExecuteScalarAsync());
    }

    private static async Task<SeedSnapshot> ReadSeedAsync(SqlConnection connection, Guid jobId)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = """
            SELECT TenantIdSha256, PrincipalIdSha256, Status, Payload, CancellationRequested,
                   LeaseOwner, FencingToken, CreatedAt, UpdatedAt, LeaseExpiresAt,
                   IdempotencyKeyHash, IdempotencyRequestHash, ParentJobId
            FROM agent.AgentJobs WHERE JobId = @JobId;
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var snapshot = new SeedSnapshot(
            reader.GetString(0), reader.GetString(1), reader.GetByte(2), reader.GetString(3), reader.GetBoolean(4),
            reader.GetString(5), reader.GetInt64(6), reader.GetDateTimeOffset(7), reader.GetDateTimeOffset(8), reader.GetDateTimeOffset(9),
            reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11), reader.IsDBNull(12) ? null : reader.GetGuid(12));
        Assert.False(await reader.ReadAsync());
        return snapshot;
    }

    private sealed record SeedSnapshot(
        string Tenant, string Principal, byte Status, string Payload, bool CancellationRequested,
        string LeaseOwner, long FencingToken, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset LeaseExpiresAt,
        string? IdempotencyKeyHash, string? IdempotencyRequestHash, Guid? ParentJobId);
}
