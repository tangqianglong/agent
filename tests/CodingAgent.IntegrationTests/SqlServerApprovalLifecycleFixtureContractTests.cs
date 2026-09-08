using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerActionJournalSchemaValidatorTests
{
    [Theory]
    [InlineData((byte)3, true)]
    [InlineData((byte)3, false)]
    [InlineData((byte)4, true)]
    [InlineData((byte)4, false)]
    public void LifecycleFixture_ExplicitlySuppliesEverySchemaColumn(byte status, bool omitRequiredTerminalEvidence)
    {
        var values = ReadLifecycleFixtureValues(CreateApprovalLifecycleInsert(status, omitRequiredTerminalEvidence));
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var table = Regex.Match(schema,
            @"CREATE TABLE agent\.AgentCommandApprovalRequests\s*\((?<columns>.*?)\s*CONSTRAINT PK_AgentCommandApprovalRequests",
            RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        Assert.True(table.Success);
        var columns = Regex.Matches(table.Groups["columns"].Value,
            @"^\s*(?<name>\w+)\s+[^\r\n]+?\s(?<nullability>NOT NULL|NULL),\s*$",
            RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        Assert.NotEmpty(columns);
        Assert.Equal(columns.Select(c => c.Groups["name"].Value).Order(StringComparer.Ordinal),
            values.Keys.Order(StringComparer.Ordinal));
        foreach (Match column in columns)
        {
            if (column.Groups["nullability"].Value == "NOT NULL")
                Assert.NotEqual("NULL", values[column.Groups["name"].Value]);
        }
    }

    [Theory]
    [InlineData((byte)3, true)]
    [InlineData((byte)3, false)]
    [InlineData((byte)4, true)]
    [InlineData((byte)4, false)]
    public void LifecycleFixture_ScopeUsesTheExplicitFixtureProject(byte status, bool omitRequiredTerminalEvidence)
    {
        var values = ReadLifecycleFixtureValues(CreateApprovalLifecycleInsert(status, omitRequiredTerminalEvidence));
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "explicit\0test:sqlserver-action-journal-schema"))).ToLowerInvariant();
        Assert.True(values.TryGetValue("ProjectScopeSchemaVersion", out var version));
        Assert.Equal("1", version);
        Assert.True(values.TryGetValue("ProjectScopeSha256", out var digest));
        Assert.Equal("'" + expected + "'", digest);
    }

    [Theory]
    [InlineData((byte)3, true)]
    [InlineData((byte)3, false)]
    [InlineData((byte)4, true)]
    [InlineData((byte)4, false)]
    public void LifecycleFixture_PreservesAllNonTargetTerminalEvidence(byte status, bool omitRequiredTerminalEvidence)
    {
        var sql = CreateApprovalLifecycleInsert(status, omitRequiredTerminalEvidence);
        var values = ReadLifecycleFixtureValues(sql);
        Assert.StartsWith("ALTER TABLE agent.AgentCommandApprovalRequests NOCHECK CONSTRAINT ALL;\n" +
            "ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT\n" +
            "    CK_AgentCommandApprovalRequests_Lifecycle;\n", sql.Replace("\r\n", "\n"));
        Assert.Equal(status.ToString(System.Globalization.CultureInfo.InvariantCulture), values["Status"]);
        Assert.Equal("@DecisionAt", values["DecisionAt"]);
        Assert.Equal(status == 3 ? "@DecisionAt" : "DATEADD(second, 2, @RequestedAt)", values["UpdatedAt"]);
        Assert.Equal("NULL", values["DecisionTicketHash"]);
        Assert.True(values.TryGetValue("DecisionAuthorizationSha256", out var authorization));
        if (status == 3)
        {
            Assert.Contains("DECLARE @DecisionAt datetimeoffset(7) = @ExpiresAt;", sql, StringComparison.Ordinal);
            Assert.Equal(omitRequiredTerminalEvidence ? "NULL" : "N'system'", values["DecisionActor"]);
            Assert.Equal("N'approval.expired'", values["DecisionReasonCode"]);
            Assert.Equal("NULL", values["DecisionIdempotencyKeyHash"]);
            Assert.Equal("NULL", authorization);
            foreach (var name in new[] { "ConsumedAt", "ConsumedLeaseOwner", "ConsumedFencingToken", "ConsumedDispatchCount" })
                Assert.Equal("NULL", values[name]);
        }
        else
        {
            Assert.Contains("DECLARE @DecisionAt datetimeoffset(7) = DATEADD(second, 1, @RequestedAt);", sql, StringComparison.Ordinal);
            Assert.Equal("N'approver'", values["DecisionActor"]);
            Assert.Equal("N'approval.granted'", values["DecisionReasonCode"]);
            Assert.Equal("REPLICATE('a', 64)", values["DecisionIdempotencyKeyHash"]);
            // Direct CHECK fixture evidence only, not a credential or operator-protocol acceptance test.
            Assert.Equal("REPLICATE('9', 64)", authorization);
            Assert.Equal("DATEADD(second, 2, @RequestedAt)", values["ConsumedAt"]);
            Assert.Equal("N'worker'", values["ConsumedLeaseOwner"]);
            Assert.Equal(omitRequiredTerminalEvidence ? "NULL" : "1", values["ConsumedFencingToken"]);
            Assert.Equal("1", values["ConsumedDispatchCount"]);
        }
    }

    [Theory]
    [InlineData((byte)3, "DecisionActor")]
    [InlineData((byte)4, "ConsumedFencingToken")]
    public void LifecycleFixture_PositiveAndNegativeDifferOnlyInTheIntendedField(byte status, string target)
    {
        var negativeSql = CreateInvalidApprovalLifecycleInsert(status);
        Assert.Equal(CreateApprovalLifecycleInsert(status, omitRequiredTerminalEvidence: true), negativeSql);
        var negative = ReadLifecycleFixtureValues(negativeSql);
        var positive = ReadLifecycleFixtureValues(CreateApprovalLifecycleInsert(status, omitRequiredTerminalEvidence: false));
        Assert.Equal(positive.Keys.Order(StringComparer.Ordinal), negative.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { target }, positive.Keys.Where(k => positive[k] != negative[k]));
        Assert.Equal("NULL", negative[target]);
        Assert.NotEqual("NULL", positive[target]);
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    [InlineData((byte)5)]
    [InlineData((byte)6)]
    [InlineData(byte.MaxValue)]
    public void LifecycleFixture_RejectsUnsupportedStatuses(byte status)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateInvalidApprovalLifecycleInsert(status));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateApprovalLifecycleInsert(status, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateApprovalLifecycleInsert(status, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LifecycleFixture_ConsumedUpdateIsAtConsumption(bool omitRequiredTerminalEvidence)
    {
        var values = ReadLifecycleFixtureValues(CreateApprovalLifecycleInsert(4, omitRequiredTerminalEvidence));
        Assert.Equal("DATEADD(second, 2, @RequestedAt)", values["ConsumedAt"]);
        Assert.Equal(values["ConsumedAt"], values["UpdatedAt"]);
    }

    [SqlServerConfiguredTheory]
    [InlineData((byte)3)]
    [InlineData((byte)4)]
    public async Task LifecycleFixture_SqlAcceptsCompleteControlAndRejectsOnlyMissingTarget(byte status)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(connectionString, CreateApprovalLifecycleInsert(status, omitRequiredTerminalEvidence: false));
        Assert.Equal(1, await ScalarAsync<int>(connectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalRequests;"));

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => ExecuteAsync(connectionString, CreateInvalidApprovalLifecycleInsert(status)));
        Assert.Equal(547, exception.Number);
        Assert.Contains("CK_AgentCommandApprovalRequests_Lifecycle", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync<int>(connectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalRequests;"));
    }

    private static Dictionary<string, string> ReadLifecycleFixtureValues(string sql)
    {
        // Deliberately limited to this generated single-row INSERT; not a SQL parser or engine simulation.
        var insert = Regex.Match(sql,
            @"INSERT INTO agent\.AgentCommandApprovalRequests\s*\((?<columns>[^)]+)\)\s*VALUES\s*\((?<values>.*)\);\s*$",
            RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        Assert.True(insert.Success);
        var columns = insert.Groups["columns"].Value.Split(',').Select(c => c.Trim()).ToArray();
        var values = SplitLifecycleFixtureExpressions(insert.Groups["values"].Value);
        Assert.Equal(columns.Length, values.Count);
        Assert.Equal(columns.Length, columns.Distinct(StringComparer.Ordinal).Count());
        return columns.Zip(values).ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
    }

    private static List<string> SplitLifecycleFixtureExpressions(string text)
    {
        var values = new List<string>();
        var depth = 0;
        var quoted = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                if (quoted && i + 1 < text.Length && text[i + 1] == '\'')
                    i++;
                else
                    quoted = !quoted;
            }
            else if (!quoted)
            {
                if (c == '(')
                    depth++;
                else if (c == ')')
                    Assert.True(--depth >= 0);
                else if (c == ',' && depth == 0)
                {
                    values.Add(text[start..i].Trim());
                    start = i + 1;
                }
            }
        }
        Assert.False(quoted);
        Assert.Equal(0, depth);
        values.Add(text[start..].Trim());
        Assert.All(values, value => Assert.NotEmpty(value));
        return values;
    }

    [Fact]
    public void LifecycleFixture_ExpressionReaderPreservesNestedCallsAndEscapedQuotedCommas()
    {
        Assert.Equal(new[] { "NEWID()", "DATEADD(second, 2, @RequestedAt)", "N'worker,''(comma)'", "NULL" },
            SplitLifecycleFixtureExpressions("NEWID(), DATEADD(second, 2, @RequestedAt), N'worker,''(comma)', NULL"));
    }

    [Theory]
    [InlineData("'unterminated")]
    [InlineData("DATEADD(second, 2, @RequestedAt")]
    [InlineData("NULL)")]
    [InlineData("NULL,,1")]
    public void LifecycleFixture_ExpressionReaderRejectsMalformedExpressions(string text)
    {
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => SplitLifecycleFixtureExpressions(text));
    }
}
