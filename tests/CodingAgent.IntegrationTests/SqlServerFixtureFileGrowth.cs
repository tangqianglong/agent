using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

// Test-only allocation policy: reduce growth overshoot without capping or erasing evidence.
internal static class SqlServerFixtureFileGrowth
{
    internal const int GrowthMegabytes = 4;
    private const string DatabasePrefix = "CodingAgentStoreTest_";

    internal static async Task ConfigureAsync(string connectionString)
    {
        var databaseName = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        RequireOwnedDatabaseName(databaseName);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var files = new List<(byte Type, string Name)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT type, name FROM sys.database_files WHERE type IN (0, 1) ORDER BY file_id;";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) files.Add((reader.GetByte(0), reader.GetString(1)));
        }
        if (!files.Any(file => file.Type == 0) || !files.Any(file => file.Type == 1))
            throw new InvalidOperationException("Owned SQL fixture database must expose both ROWS and LOG files.");

        // Validate all commands before mutation; never assume the logical names inherited from model.
        var commands = files.Select(file => BuildCommand(databaseName, file.Name)).ToArray();
        foreach (var sql in commands)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        await using var verify = connection.CreateCommand();
        verify.CommandText = "SELECT COUNT(*) FROM sys.database_files WHERE type IN (0, 1) AND (growth <> 512 OR is_percent_growth <> 0);";
        if (await verify.ExecuteScalarAsync() is not int mismatches || mismatches != 0)
            throw new InvalidOperationException("Owned SQL fixture file-growth configuration did not take effect.");
    }

    internal static string BuildCommand(string databaseName, string logicalFileName)
    {
        RequireOwnedDatabaseName(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalFileName);
        if (logicalFileName.Length > 128)
            throw new ArgumentException("SQL logical file name exceeds sysname length.", nameof(logicalFileName));
        var escapedFileName = logicalFileName.Replace("'", "''", StringComparison.Ordinal);
        return $"ALTER DATABASE [{databaseName}] MODIFY FILE (NAME = N'{escapedFileName}', FILEGROWTH = {GrowthMegabytes}MB);";
    }

    private static void RequireOwnedDatabaseName(string databaseName)
    {
        if (databaseName.Length != DatabasePrefix.Length + 32 ||
            !databaseName.StartsWith(DatabasePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(databaseName.AsSpan(DatabasePrefix.Length), "N", out _))
            throw new ArgumentException("File-growth configuration is restricted to uniquely owned SQL fixture databases.", nameof(databaseName));
    }
}
