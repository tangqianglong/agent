using System.Data;
using CodingAgent.Api.Jobs;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerAgentJobDecisionResponseProtocolTests
{
    [Fact]
    public void SchemaProcedure_EmitsOneNamedIntDispositionForEveryOutcome()
    {
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var start = schema.IndexOf(
            "CREATE OR ALTER PROCEDURE agent.SubmitAgentJobDecision",
            StringComparison.Ordinal);
        var end = schema.IndexOf("\nGO\n", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var procedure = schema[start..end];

        foreach (var expected in new[]
                 {
                     "SELECT @Disposition AS Disposition;",
                     "SELECT CAST(2 AS int) AS Disposition;",
                     "SELECT CAST(3 AS int) AS Disposition;",
                     "SELECT CAST(0 AS int) AS Disposition;"
                 })
        {
            Assert.Contains(expected, procedure, StringComparison.Ordinal);
        }

        Assert.Equal(3, CountOccurrences(procedure, "SELECT CAST(3 AS int) AS Disposition;"));
        Assert.Equal(6, CountOccurrences(procedure, " AS Disposition;"));
        Assert.Contains("SET NOCOUNT ON;", procedure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, AgentJobDecisionDisposition.Submitted)]
    [InlineData(1, AgentJobDecisionDisposition.ExactReplay)]
    [InlineData(2, AgentJobDecisionDisposition.NotFound)]
    [InlineData(3, AgentJobDecisionDisposition.DecisionConflict)]
    [InlineData(4, AgentJobDecisionDisposition.IdempotencyConflict)]
    public async Task ReaderProtocol_AcceptsEachDefinedDisposition(
        int value,
        AgentJobDecisionDisposition expected)
    {
        using var reader = CreateReader(CreateResultTable(values: [value]));

        var actual = await SqlServerAgentJobStore.ReadDecisionDispositionAsync(
            reader,
            CancellationToken.None);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task ReaderProtocol_RejectsZeroColumns()
    {
        using var reader = CreateReader(new DataTable());

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("exactly one column", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderProtocol_RejectsExtraColumn()
    {
        var table = CreateResultTable(values: [0]);
        table.Columns.Add("Unexpected", typeof(string));
        using var reader = CreateReader(table);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("exactly one column", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderProtocol_RejectsWrongColumnName()
    {
        using var reader = CreateReader(CreateResultTable(columnName: "Result", values: [0]));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("column name Disposition", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderProtocol_RejectsWrongClrType()
    {
        using var reader = CreateReader(CreateResultTable(columnType: typeof(short), values: [(short)0]));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("CLR type Int32", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderProtocol_RejectsZeroRows()
    {
        using var reader = CreateReader(CreateResultTable());

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("received none", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderProtocol_RejectsNullDisposition()
    {
        using var reader = CreateReader(CreateResultTable(values: [DBNull.Value]));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("must not be null", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderProtocol_RejectsExtraRow()
    {
        using var reader = CreateReader(CreateResultTable(values: [0, 1]));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("more than one", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(int.MaxValue)]
    public async Task ReaderProtocol_RejectsUnknownDisposition(int value)
    {
        using var reader = CreateReader(CreateResultTable(values: [value]));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("outside the supported protocol range", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReaderProtocol_RejectsAdditionalResultSet()
    {
        using var reader = CreateReader(
            CreateResultTable(values: [0]),
            CreateResultTable(values: [1]));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => SqlServerAgentJobStore.ReadDecisionDispositionAsync(reader, CancellationToken.None));

        Assert.Contains("additional result set", exception.Message, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static DataTableReader CreateReader(params DataTable[] tables) => new(tables);

    private static DataTable CreateResultTable(
        string columnName = "Disposition",
        Type? columnType = null,
        params object[] values)
    {
        var table = new DataTable();
        table.Columns.Add(columnName, columnType ?? typeof(int));
        foreach (var value in values) table.Rows.Add(value);
        return table;
    }
}
