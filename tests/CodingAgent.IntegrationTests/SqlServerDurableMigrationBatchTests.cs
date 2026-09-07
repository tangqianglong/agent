using System.Data;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerDurableMigrationBatchTests(SqlServerAgentJobStoreDatabase database)
{
    private const string Table = "agent.AgentActionOperations";
    private const string BinaryCollation = "Latin1_General_100_BIN2";
    private static readonly Column[] Receipt = [new("ExpectedReceiptSchemaVersion", "smallint", 2)];
    private static readonly Column[] Writer =
    [
        new("PreparedWriterArtifactSchemaVersion", "smallint", 2),
        new("PreparedWriterArtifactSha256", "char", 64),
        new("DispatchWriterArtifactSchemaVersion", "smallint", 2),
        new("DispatchWriterArtifactSha256", "char", 64)
    ];
    private static readonly Column[] Command =
    [
        new("CommandExecutionContractSchemaVersion", "smallint", 2),
        new("CommandEnvironmentSchemaVersion", "smallint", 2),
        new("CommandEnvironmentSha256", "char", 64),
        new("CommandExecutionBackend", "nvarchar", 32),
        new("CommandEnvironmentDescriptorContractId", "nvarchar", 256),
        new("CommandBackendContractId", "nvarchar", 256),
        new("CommandLifecycleContractId", "nvarchar", 256),
        new("CommandCaptureContractId", "nvarchar", 256),
        new("CommandRoutingContractId", "nvarchar", 256),
        new("CommandToolContractId", "nvarchar", 256),
        new("CommandTargetEnvironmentSchemaVersion", "smallint", 2),
        new("CommandTargetEnvironmentDescriptorContractId", "nvarchar", 256),
        new("CommandTargetEnvironmentSha256", "char", 64),
        new("CommandToolArtifactSchemaVersion", "smallint", 2),
        new("CommandToolArtifactSha256", "char", 64)
    ];
    private static readonly Column[] AllColumns = [.. Receipt, .. Writer, .. Command];
    private static readonly string[] AllConstraints =
    [
        "CK_AgentActionOperations_ExpectedReceiptSchemaVersion",
        "CK_AgentActionOperations_PreparedWriterArtifactIdentity",
        "CK_AgentActionOperations_DispatchWriterArtifactIdentity",
        "CK_AgentActionOperations_CommandExecutionContract"
    ];

    public static IEnumerable<object[]> ColumnNames => AllColumns.Select(column => new object[] { column.Name });

    [Theory]
    [InlineData("receipt")]
    [InlineData("writer")]
    [InlineData("command")]
    public void Additions_AreCompiledBeforeTheirValidationConsumers(string group)
    {
        var batches = Batches(Migration()).ToArray();
        var consumer = group switch
        {
            "receipt" => "WHERE ExpectedReceiptSchemaVersion IS NOT NULL",
            "writer" => "(PreparedWriterArtifactSchemaVersion IS NULL AND PreparedWriterArtifactSha256 IS NOT NULL)",
            "command" => "CONSTRAINT CK_AgentActionOperations_CommandExecutionContract CHECK",
            _ => throw new ArgumentOutOfRangeException(nameof(group))
        };
        var consumerBatch = Assert.Single(batches.Select((text, index) => (text, index)),
            batch => batch.text.Contains(consumer, StringComparison.Ordinal)).index;
        foreach (var column in Group(group))
        {
            var additionBatch = Assert.Single(batches.Select((text, index) => (text, index)),
                batch => batch.text.Contains(column.Addition, StringComparison.Ordinal)).index;
            Assert.True(additionBatch < consumerBatch,
                $"{column.Name} must be added in an earlier batch than its validation; addition={additionBatch}, consumer={consumerBatch}.");
        }
    }

    [Theory]
    [MemberData(nameof(ColumnNames))]
    public void Additions_RetainExactNullableTypesWithoutDefaultsOrInventedBackfill(string name)
    {
        var column = Assert.Single(AllColumns, column => column.Name == name);
        var migration = Migration();
        var guardedAddition = $"IF COL_LENGTH(N'{Table}', N'{name}') IS NULL\n    {column.Addition}";
        Assert.Single(Regex.Matches(migration, Regex.Escape(guardedAddition)));
        Assert.DoesNotMatch(@"(?im)^\s*(UPDATE|DELETE|INSERT|MERGE)\b", migration);
        Assert.DoesNotMatch(@"(?i)\bDEFAULT\b", column.Addition);
    }

    [Fact]
    public void Migration_RetainsInvalidDataRejectionAndTrustedConstraints()
    {
        var migration = Migration();
        Assert.Contains("THROW 51037,", migration, StringComparison.Ordinal);
        Assert.Contains("THROW 51039,", migration, StringComparison.Ordinal);
        Assert.Contains("ExpectedReceiptSchemaVersion <= 0", migration, StringComparison.Ordinal);
        Assert.Contains("PreparedWriterArtifactSchemaVersion <> 1", migration, StringComparison.Ordinal);
        Assert.Contains("DispatchWriterArtifactSchemaVersion <> 1", migration, StringComparison.Ordinal);
        foreach (var constraint in AllConstraints)
        {
            Assert.Matches(@"ALTER TABLE agent\.AgentActionOperations WITH CHECK ADD\s+CONSTRAINT " + constraint + @" CHECK", migration);
            Assert.Matches(@"WITH CHECK CHECK CONSTRAINT\s+(?:CK_AgentActionOperations_PreparedWriterArtifactIdentity,\s*)?" + constraint, migration);
        }
    }

    [SqlServerConfiguredTheory]
    [InlineData("receipt")]
    [InlineData("writer")]
    [InlineData("command")]
    public async Task FullSchema_RepairsLegacyColumnsTwiceAndPassesJournalStartup(string group)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        foreach (var constraint in Constraints(group))
            await ExecuteAsync(connectionString, $"ALTER TABLE {Table} DROP CONSTRAINT [{constraint}];");
        await ExecuteAsync(connectionString,
            $"ALTER TABLE {Table} DROP COLUMN {string.Join(", ", Group(group).Select(column => $"[{column.Name}]"))};");

        // Run the complete production migration, not just the isolated regression excerpt.
        await database.ApplySchemaAsync(connectionString);
        await AssertCatalogAsync(connectionString);
        await database.ApplySchemaAsync(connectionString);
        await AssertCatalogAsync(connectionString);
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
    }

    [SqlServerConfiguredFact]
    public async Task ExactMigration_PreservesLegacyNullsAndRowsWithoutCreatingDefaults()
    {
        database.RequireAvailable();
        var connectionString = await CreateLegacyRowsAsync();
        await ApplyExactMigrationAsync(connectionString);
        await AssertCatalogAsync(connectionString);
        await AssertLegacyRowsAsync(connectionString);
        await ApplyExactMigrationAsync(connectionString);
        await AssertCatalogAsync(connectionString);
        await AssertLegacyRowsAsync(connectionString);
    }

    [SqlServerConfiguredTheory]
    [InlineData("receipt", 51037)]
    [InlineData("writer", 51039)]
    [InlineData("command", 547)]
    public async Task ExactMigration_RejectsInvalidExistingDataWithoutRewritingIt(string group, int errorNumber)
    {
        database.RequireAvailable();
        var connectionString = await CreateLegacyRowsAsync();
        await ApplyExactMigrationAsync(connectionString);
        var constraint = Constraints(group)[0];
        var column = Group(group)[0].Name;
        var invalidValue = group == "receipt" ? (short)0 : (short)2;
        await ExecuteAsync(connectionString, $"ALTER TABLE {Table} DROP CONSTRAINT [{constraint}];");
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var update = connection.CreateCommand();
            update.CommandTimeout = 60;
            update.CommandText = $"UPDATE {Table} SET [{column}] = @InvalidValue WHERE ProbeId = 1;";
            update.Parameters.Add(new SqlParameter("@InvalidValue", SqlDbType.SmallInt) { Value = invalidValue });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        var error = await Assert.ThrowsAsync<SqlException>(() => ApplyExactMigrationAsync(connectionString));
        Assert.Equal(errorNumber, error.Number);
        await AssertLegacyRowsAsync(connectionString, column, invalidValue);
    }

    private async Task<string> CreateLegacyRowsAsync()
    {
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        await ExecuteAsync(connectionString, "CREATE SCHEMA agent;");
        await ExecuteAsync(connectionString, """
            CREATE TABLE agent.AgentActionOperations
            (
                ProbeId int NOT NULL PRIMARY KEY,
                ActionType nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
                Marker nvarchar(32) NOT NULL
            );
            INSERT agent.AgentActionOperations(ProbeId, ActionType, Marker)
            VALUES (1, N'process/command', N'original-command'), (2, N'file/write', N'original-file');
            """);
        return connectionString;
    }

    private static async Task AssertCatalogAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = $"""
            SELECT c.name, TYPE_NAME(c.system_type_id), c.max_length, c.is_nullable,
                   c.collation_name, c.default_object_id
            FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'agent.AgentActionOperations')
              AND c.name IN ({string.Join(", ", AllColumns.Select((_, index) => $"@Column{index}"))});
            SELECT name, is_disabled, is_not_trusted, is_not_for_replication, definition
            FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations');
            """;
        for (var index = 0; index < AllColumns.Length; index++)
            command.Parameters.Add(new SqlParameter($"@Column{index}", SqlDbType.NVarChar, 128) { Value = AllColumns[index].Name });
        await using var reader = await command.ExecuteReaderAsync();
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            var column = Assert.Single(AllColumns, column => column.Name == reader.GetString(0));
            Assert.True(names.Add(column.Name));
            Assert.Equal(column.Type, reader.GetString(1));
            Assert.Equal(column.Bytes, reader.GetInt16(2));
            Assert.True(reader.GetBoolean(3));
            if (column.Type == "smallint") Assert.True(reader.IsDBNull(4));
            else Assert.Equal(BinaryCollation, reader.GetString(4));
            Assert.Equal(0, reader.GetInt32(5));
        }
        Assert.Equal(AllColumns.Length, names.Count);
        Assert.True(await reader.NextResultAsync());
        var constraints = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            if (!AllConstraints.Contains(reader.GetString(0), StringComparer.Ordinal)) continue;
            Assert.True(constraints.Add(reader.GetString(0)));
            Assert.False(reader.GetBoolean(1));
            Assert.False(reader.GetBoolean(2));
            Assert.False(reader.GetBoolean(3));
            Assert.False(string.IsNullOrWhiteSpace(reader.GetString(4)));
        }
        Assert.Equal(AllConstraints.Length, constraints.Count);
    }

    private static async Task AssertLegacyRowsAsync(string connectionString, string? changedColumn = null, short changedValue = 0)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = $"SELECT ProbeId, ActionType, Marker, {string.Join(", ", AllColumns.Select(column => $"[{column.Name}]"))} FROM {Table} ORDER BY ProbeId;";
        await using var reader = await command.ExecuteReaderAsync();
        for (var id = 1; id <= 2; id++)
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(id, reader.GetInt32(0));
            Assert.Equal(id == 1 ? "process/command" : "file/write", reader.GetString(1));
            Assert.Equal(id == 1 ? "original-command" : "original-file", reader.GetString(2));
            for (var index = 0; index < AllColumns.Length; index++)
            {
                if (id == 1 && AllColumns[index].Name == changedColumn)
                    Assert.Equal(changedValue, reader.GetInt16(index + 3));
                else Assert.True(reader.IsDBNull(index + 3));
            }
        }
        Assert.False(await reader.ReadAsync());
    }

    private static async Task ApplyExactMigrationAsync(string connectionString)
    {
        foreach (var batch in Batches(Migration())) await ExecuteAsync(connectionString, batch);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static string Migration()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()).Replace("\r\n", "\n", StringComparison.Ordinal);
        const string start = "IF COL_LENGTH(N'agent.AgentActionOperations', N'ExpectedReceiptSchemaVersion') IS NULL";
        const string end = "ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT\n    CK_AgentActionOperations_CommandExecutionContract;";
        var first = script.IndexOf(start, StringComparison.Ordinal);
        var last = script.IndexOf(end, first, StringComparison.Ordinal);
        Assert.True(first >= 0 && last > first);
        return script[first..(last + end.Length)];
    }

    private static IEnumerable<string> Batches(string sql) =>
        Regex.Split(sql, @"^\s*GO\s*(?:--.*)?$", RegexOptions.Multiline | RegexOptions.IgnoreCase).Where(batch => !string.IsNullOrWhiteSpace(batch));

    private static Column[] Group(string group) => group switch
    {
        "receipt" => Receipt,
        "writer" => Writer,
        "command" => Command,
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    private static string[] Constraints(string group) => group switch
    {
        "receipt" => [AllConstraints[0]],
        "writer" => [AllConstraints[1], AllConstraints[2]],
        "command" => [AllConstraints[3]],
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    private sealed record Column(string Name, string Type, short Bytes)
    {
        public string Addition => $"ALTER TABLE {Table} ADD {Name} " + (Type switch
        {
            "smallint" => "smallint",
            "char" => $"char({Bytes}) COLLATE {BinaryCollation}",
            "nvarchar" => $"nvarchar({Bytes / 2}) COLLATE {BinaryCollation}",
            _ => throw new InvalidOperationException("Unexpected reviewed column type.")
        }) + " NULL;";
    }
}
