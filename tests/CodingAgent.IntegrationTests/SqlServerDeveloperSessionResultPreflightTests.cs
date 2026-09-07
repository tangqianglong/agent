using System.Data;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.DeveloperSessionResultPreflight;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerDeveloperSessionResultPreflightTests(SqlServerAgentJobStoreDatabase database)
{
    private const string MinimalSchema = """
        CREATE SCHEMA agent AUTHORIZATION dbo;
        GO

        CREATE TABLE agent.AgentDeveloperSessionCheckpoints
        (
            SessionId uniqueidentifier NOT NULL
                CONSTRAINT PK_TestDeveloperSessionCheckpoints PRIMARY KEY,
            SessionGeneration uniqueidentifier NOT NULL,
            State tinyint NOT NULL
        );

        CREATE TABLE agent.AgentDeveloperSessionResults
        (
            SessionId uniqueidentifier NOT NULL
                CONSTRAINT PK_TestDeveloperSessionResults PRIMARY KEY,
            SessionGeneration uniqueidentifier NOT NULL,
            SchemaVersion smallint NOT NULL,
            PatchPayload nvarchar(max) NOT NULL,
            PatchHash char(64) NOT NULL
        );
        """;

    [SqlServerConfiguredFact]
    public async Task SqlSource_CleanSchemaV2RowCompletesFullScan()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var sessionId = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var artifact = CreateArtifact();
        await InsertCheckpointAsync(
            connectionString,
            sessionId,
            generation,
            DeveloperSessionCheckpointState.Completed);
        await InsertResultAsync(connectionString, sessionId, generation, artifact);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Null(report.ScanFailureCode);
        Assert.Equal(1, report.RecordsScanned);
        Assert.Equal(1, report.CompletedCheckpoints);
        Assert.Equal(1, report.CompletionResultsScanned);
        Assert.Equal(1, report.CompatibleCompletedResults);
        Assert.Empty(report.Issues);
        var schema = Assert.Single(report.SchemaDistribution);
        Assert.Equal((short)DeveloperSessionCompletionArtifactProtocol.CurrentSchemaVersion, schema.SchemaVersion);
        Assert.Equal(1, schema.Count);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_FullOuterJoinReportsMissingAndOrphanRows()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        await InsertCheckpointAsync(
            connectionString,
            Guid.NewGuid(),
            Guid.NewGuid(),
            DeveloperSessionCheckpointState.Completed);
        await InsertResultAsync(
            connectionString,
            Guid.NewGuid(),
            Guid.NewGuid(),
            CreateArtifact());

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(2, report.RecordsScanned);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == DeveloperSessionResultPreflightIssueCode.MissingCompletionResult &&
                issue.Count == 1);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == DeveloperSessionResultPreflightIssueCode.MissingCheckpoint &&
                issue.Count == 1);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_OversizedPayloadReturnsLengthWithoutMaterializingPayload()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var sessionId = Guid.NewGuid();
        var generation = Guid.NewGuid();
        await InsertCheckpointAsync(
            connectionString,
            sessionId,
            generation,
            DeveloperSessionCheckpointState.Completed);
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT agent.AgentDeveloperSessionResults
                    (SessionId, SessionGeneration, SchemaVersion, PatchPayload, PatchHash)
                VALUES
                    (@SessionId, @SessionGeneration, @SchemaVersion,
                     REPLICATE(CONVERT(nvarchar(max), N'x'), @PayloadCharacters), @PatchHash);
                """;
            command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = sessionId });
            command.Parameters.Add(new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier) { Value = generation });
            command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt)
            {
                Value = DeveloperSessionCompletionArtifactProtocol.CurrentSchemaVersion
            });
            command.Parameters.Add(new SqlParameter("@PayloadCharacters", SqlDbType.Int)
            {
                Value = DeveloperSessionCompletionArtifactProtocol.MaximumPatchPayloadCharacters + 1
            });
            command.Parameters.Add(new SqlParameter("@PatchHash", SqlDbType.Char, 64)
            {
                Value = new string('0', 64)
            });
            await command.ExecuteNonQueryAsync();
        }

        var records = await ReadRecordsAsync(connectionString);
        var record = Assert.Single(records);

        Assert.Equal(
            DeveloperSessionResultPreflightLimits.MaximumPatchPayloadBytes + sizeof(char),
            record.PatchPayloadByteLength);
        Assert.Null(record.PatchPayload);

        var report = await ScanAsync(connectionString);
        var oversized = Assert.Single(
            report.Issues,
            issue => issue.Code == DeveloperSessionResultPreflightIssueCode.OversizedResultPayload);
        Assert.Equal(1, oversized.Count);
        Assert.DoesNotContain(
            report.Issues,
            issue => issue.Code == DeveloperSessionResultPreflightIssueCode.InvalidResultEnvelope);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_MissingResultTableFailsScanClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync("""
            CREATE SCHEMA agent AUTHORIZATION dbo;
            GO
            CREATE TABLE agent.AgentDeveloperSessionCheckpoints
            (
                SessionId uniqueidentifier NOT NULL PRIMARY KEY,
                SessionGeneration uniqueidentifier NOT NULL,
                State tinyint NOT NULL
            );
            """);

        var report = await ScanAsync(connectionString);

        Assert.False(report.ScanCompleted);
        Assert.Equal(
            DeveloperSessionResultScanFailureCode.QueryFailed.ToString(),
            report.ScanFailureCode);
        Assert.Equal(0, report.RecordsScanned);
    }

    private static async Task<DeveloperSessionResultPreflightReport> ScanAsync(
        string connectionString)
    {
        var environmentVariable = "CODING_AGENT_TEST_RESULT_PREFLIGHT_" +
            Guid.NewGuid().ToString("N").ToUpperInvariant();
        Environment.SetEnvironmentVariable(environmentVariable, connectionString);
        try
        {
            return await DeveloperSessionResultPreflightScanner.ScanAsync(
                new SqlServerDeveloperSessionResultRecordSource(environmentVariable, 30),
                TimeProvider.System);
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentVariable, null);
        }
    }

    private static async Task<IReadOnlyList<DeveloperSessionResultRecord>> ReadRecordsAsync(
        string connectionString)
    {
        var environmentVariable = "CODING_AGENT_TEST_RESULT_PREFLIGHT_" +
            Guid.NewGuid().ToString("N").ToUpperInvariant();
        Environment.SetEnvironmentVariable(environmentVariable, connectionString);
        try
        {
            var records = new List<DeveloperSessionResultRecord>();
            await foreach (var record in new SqlServerDeveloperSessionResultRecordSource(
                environmentVariable,
                30).ReadAsync())
            {
                records.Add(record);
            }

            return records;
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentVariable, null);
        }
    }

    private static async Task InsertCheckpointAsync(
        string connectionString,
        Guid sessionId,
        Guid generation,
        DeveloperSessionCheckpointState state)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.AgentDeveloperSessionCheckpoints
                (SessionId, SessionGeneration, State)
            VALUES
                (@SessionId, @SessionGeneration, @State);
            """;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = sessionId });
        command.Parameters.Add(new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier) { Value = generation });
        command.Parameters.Add(new SqlParameter("@State", SqlDbType.TinyInt) { Value = (byte)state });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertResultAsync(
        string connectionString,
        Guid sessionId,
        Guid generation,
        DeveloperSessionCompletionArtifact artifact)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.AgentDeveloperSessionResults
                (SessionId, SessionGeneration, SchemaVersion, PatchPayload, PatchHash)
            VALUES
                (@SessionId, @SessionGeneration, @SchemaVersion, @PatchPayload, @PatchHash);
            """;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = sessionId });
        command.Parameters.Add(new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier) { Value = generation });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = artifact.SchemaVersion });
        command.Parameters.Add(new SqlParameter("@PatchPayload", SqlDbType.NVarChar, -1) { Value = artifact.PatchPayload });
        command.Parameters.Add(new SqlParameter("@PatchHash", SqlDbType.Char, 64) { Value = artifact.PatchHash });
        await command.ExecuteNonQueryAsync();
    }

    private static DeveloperSessionCompletionArtifact CreateArtifact()
    {
        const string original = "old\r\n";
        return DeveloperSessionCompletionArtifactProtocol.Create(new CodePatch
        {
            WorkItemId = "sql-preflight-integration",
            AuthorRole = "developer",
            Summary = "persisted SQL completion result",
            Changes =
            [
                new FilePatch
                {
                    FilePath = "src/example.cs",
                    Operation = PatchOperation.Update,
                    OriginalContentHash = Convert.ToHexString(
                        SHA256.HashData(Encoding.UTF8.GetBytes(original))),
                    OriginalContent = original,
                    NewContent = "new\r\n",
                    UnifiedDiff = "@@ -1 +1 @@",
                    Reason = "integration test"
                }
            ],
            SuggestedCommands = ["dotnet test"]
        });
    }
}
