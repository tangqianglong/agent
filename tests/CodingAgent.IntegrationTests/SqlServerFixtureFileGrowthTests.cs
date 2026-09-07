using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerFixtureFileGrowthTests(
    SqlServerAgentJobStoreDatabase database,
    ITestOutputHelper output)
{
    private const string OwnedName = "CodingAgentStoreTest_0123456789abcdef0123456789abcdef";

    [Fact]
    public void Factory_RegistersOwnershipThenConfiguresGrowthBeforeSchemaApplication()
    {
        var path = RepositoryTestPaths.GetRepositoryFile(
            "tests", "CodingAgent.IntegrationTests", "SqlServerAgentJobStoreTests.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var fixture = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(),
            type => type.Identifier.ValueText == nameof(SqlServerAgentJobStoreDatabase));
        var method = Assert.Single(fixture.Members.OfType<MethodDeclarationSyntax>(),
            candidate => candidate.Identifier.ValueText == nameof(SqlServerAgentJobStoreDatabase.CreateDatabaseAsync));
        var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        var register = Assert.Single(calls, call => call.ToString() == "_databases.Add(databaseName)");
        var configure = Assert.Single(calls, call =>
            call.ToString() == "SqlServerFixtureFileGrowth.ConfigureAsync(databaseConnection)");
        var schema = Assert.Single(calls, call => call.ToString() == "ExecuteBatchesAsync(databaseConnection, schema)");
        Assert.True(register.SpanStart < configure.SpanStart && configure.SpanStart < schema.SpanStart);
        Assert.IsType<AwaitExpressionSyntax>(configure.Parent);
        Assert.Same(method.Body, configure.Parent!.Parent!.Parent);
        Assert.Empty(method.DescendantNodes().OfType<CatchClauseSyntax>());
    }

    [Theory]
    [InlineData("data", "data")]
    [InlineData("file'quote", "file''quote")]
    [InlineData("file]bracket", "file]bracket")]
    [InlineData("x'); ALTER DATABASE [master] SET RECOVERY SIMPLE;--", "x''); ALTER DATABASE [master] SET RECOVERY SIMPLE;--")]
    [InlineData("Unicode_数据", "Unicode_数据")]
    [InlineData("line\nname", "line\nname")]
    public void Command_ChangesOnlyFixedGrowthAndEscapesLogicalFileLiteral(string name, string escaped)
    {
        Assert.Equal($"ALTER DATABASE [{OwnedName}] MODIFY FILE (NAME = N'{escaped}', FILEGROWTH = 4MB);",
            SqlServerFixtureFileGrowth.BuildCommand(OwnedName, name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("master")]
    [InlineData("model")]
    [InlineData("tempdb")]
    [InlineData("msdb")]
    [InlineData("UserDatabase")]
    [InlineData("CodingAgentStoreTest_")]
    [InlineData("CodingAgentStoreTest_0123456789abcdef0123456789abcdeg")]
    [InlineData("CodingAgentStoreTest_0123456789abcdef0123456789abcdef_extra")]
    [InlineData("CodingAgentStoreTest_0123456789abcdef0123456789abcdef]; DROP DATABASE [master];--")]
    [InlineData("codingagentstoretest_0123456789abcdef0123456789abcdef")]
    public async Task Command_RejectsUnownedTargetsBeforeOpeningAConnection(string name)
    {
        Assert.Throws<ArgumentException>(() => SqlServerFixtureFileGrowth.BuildCommand(name, "data"));
        var builder = new SqlConnectionStringBuilder { DataSource = "invalid.invalid", InitialCatalog = name };
        await Assert.ThrowsAsync<ArgumentException>(() => SqlServerFixtureFileGrowth.ConfigureAsync(builder.ConnectionString));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Command_RejectsMissingLogicalNames(string? name) =>
        Assert.ThrowsAny<ArgumentException>(() => SqlServerFixtureFileGrowth.BuildCommand(OwnedName, name!));

    [Fact]
    public void Command_RejectsOversizedLogicalNamesButAllowsSysnameBoundary()
    {
        Assert.Throws<ArgumentException>(() => SqlServerFixtureFileGrowth.BuildCommand(OwnedName, new string('x', 129)));
        Assert.Contains(new string('x', 128), SqlServerFixtureFileGrowth.BuildCommand(OwnedName, new string('x', 128)), StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Factory_ConfiguresActualFilesWithoutChangingSystemSettings(bool fullSchema, bool hostileLogicalName)
    {
        database.RequireAvailable();
        var before = await ReadSystemSettingsAsync(database.ConnectionString!);
        var connectionString = await database.CreateDatabaseAsync(fullSchema
            ? File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()) : string.Empty);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        if (hostileLogicalName)
        {
            await using var read = connection.CreateCommand();
            read.CommandText = "SELECT TOP (1) name FROM sys.database_files WHERE type = 1 ORDER BY file_id;";
            var name = Assert.IsType<string>(await read.ExecuteScalarAsync()).Replace("'", "''", StringComparison.Ordinal);
            const string renamed = "fixture]'; ALTER DATABASE [master] SET RECOVERY SIMPLE;--";
            await using var rename = connection.CreateCommand();
            var escaped = renamed.Replace("'", "''", StringComparison.Ordinal);
            rename.CommandText = $"ALTER DATABASE [{connection.Database}] MODIFY FILE (NAME = N'{name}', NEWNAME = N'{escaped}');";
            await rename.ExecuteNonQueryAsync();
            rename.CommandText = $"ALTER DATABASE [{connection.Database}] MODIFY FILE (NAME = N'{escaped}', FILEGROWTH = 64MB);";
            await rename.ExecuteNonQueryAsync();
            await SqlServerFixtureFileGrowth.ConfigureAsync(connectionString);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, size, growth, is_percent_growth FROM sys.database_files WHERE type IN (0, 1) ORDER BY file_id;";
        await using var reader = await command.ExecuteReaderAsync();
        var types = new HashSet<byte>();
        long totalBytes = 0;
        while (await reader.ReadAsync())
        {
            types.Add(reader.GetByte(0));
            var sizeBytes = reader.GetInt32(1) * 8192L;
            totalBytes += sizeBytes;
            Assert.Equal(512, reader.GetInt32(2));
            Assert.False(reader.GetBoolean(3));
            output.WriteLine($"Owned fixture file: type={reader.GetByte(0)}, sizeBytes={sizeBytes}, growthBytes={reader.GetInt32(2) * 8192L}");
        }
        Assert.Equal(new byte[] { 0, 1 }, types.Order());
        Assert.Equal(before, await ReadSystemSettingsAsync(connectionString));
        output.WriteLine($"Owned fixture measured allocation: fullSchema={fullSchema}, hostileLogicalName={hostileLogicalName}, totalBytes={totalBytes}; not a collection disk budget.");
    }

    private static async Task<string[]> ReadSystemSettingsAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONCAT(d.database_id, ':', f.file_id, ':', f.growth, ':', f.is_percent_growth, ':', f.max_size, ':', d.recovery_model) FROM sys.databases AS d INNER JOIN sys.master_files AS f ON f.database_id = d.database_id WHERE d.database_id <= 4 ORDER BY d.database_id, f.file_id;";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        Assert.NotEmpty(rows);
        return rows.ToArray();
    }
}
