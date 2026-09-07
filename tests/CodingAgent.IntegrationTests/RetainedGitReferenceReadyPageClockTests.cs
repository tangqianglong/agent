using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Text.RegularExpressions;
using CodingAgent.Api.CommitRetention;

namespace CodingAgent.IntegrationTests;

public sealed class RetainedGitReferenceReadyPageClockTests
{
    private const string Procedure = "ListReadyRetainedGitReferences";
    private const string Projection = "ManualRecoveryAt, @DatabaseNow AS ObservedAt";
    private static readonly DateTimeOffset DatabaseNow = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly Guid FirstId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid SecondId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly (string Name, Type Type)[] SnapshotSchema =
    [
        ("RetentionId", typeof(Guid)), ("JobId", typeof(Guid)), ("RunId", typeof(Guid)),
        ("RunAttemptId", typeof(Guid)), ("WorkspaceId", typeof(Guid)), ("WorkspaceGeneration", typeof(Guid)),
        ("RepositoryIdentity", typeof(string)), ("SourceLockIdentity", typeof(string)),
        ("ReferenceName", typeof(string)), ("ExpectedObjectId", typeof(string)),
        ("ExpiresAt", typeof(DateTimeOffset)), ("CreatedAt", typeof(DateTimeOffset)),
        ("Status", typeof(byte)), ("Revision", typeof(long)), ("AttemptCount", typeof(int)),
        ("NextAttemptAt", typeof(DateTimeOffset)), ("LastFailureCode", typeof(string)),
        ("UpdatedAt", typeof(DateTimeOffset)), ("DispatchedAt", typeof(DateTimeOffset)),
        ("CompletedAt", typeof(DateTimeOffset)), ("ManualRecoveryAt", typeof(DateTimeOffset))
    ];

    // These behavioral probes use the checked-in SQL's protocol shape in each phase.
    // Only metadata (21 vs 22 columns) follows the schema, never expected outcomes.
    [Theory]
    [InlineData((byte)0, -60)]
    [InlineData((byte)1, -60)]
    [InlineData((byte)0, 0)]
    [InlineData((byte)1, 60)]
    public async Task DatabaseCutoff_DueRowsDoNotDependOnCallerClock(byte status, int callerMinutes)
    {
        using var table = Table(CurrentSchemaHasCutoff()); Add(table, DatabaseNow, status: status);
        var item = Assert.Single(await Parse(table, DatabaseNow.AddMinutes(callerMinutes)));
        Assert.Equal(DatabaseNow, item.NextAttemptAt);
        Assert.Equal(FirstId, item.Definition.RetentionId);
        Assert.Equal((RetainedGitReferenceStatus)status, item.Status);
    }

    [Theory]
    [InlineData((byte)0, 0)]
    [InlineData((byte)1, 0)]
    [InlineData((byte)0, 60)]
    [InlineData((byte)1, 60)]
    public async Task DatabaseCutoff_FutureRowsFailEvenIfCallerIsAhead(byte status, int callerMinutes)
    {
        using var table = Table(CurrentSchemaHasCutoff()); Add(table, DatabaseNow.AddTicks(1), status: status);
        await Reject(table, DatabaseNow.AddMinutes(callerMinutes), "ineligible record");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingCutoffFailsClosedEvenForEmptyPages(bool hasRow)
    {
        using var table = Table(false); if (hasRow) Add(table, DatabaseNow);
        await Reject(table, DatabaseNow, "column count");
    }

    [Fact]
    public async Task NullCutoffFailsClosed()
    {
        using var table = Table(true); Add(table, DatabaseNow, cutoff: DBNull.Value);
        await Reject(table, DatabaseNow, "datetimeoffset");
    }

    [Theory]
    [InlineData("string", true)]
    [InlineData("datetime", true)]
    [InlineData("string", false)]
    [InlineData("datetime", false)]
    public async Task WrongCutoffTypeFailsClosedIncludingEmptyPages(string kind, bool hasRow)
    {
        using var table = Table(true, kind == "string" ? typeof(string) : typeof(DateTime));
        if (hasRow) Add(table, DatabaseNow, cutoff: kind == "string" ? DatabaseNow.ToString("O") : DatabaseNow.UtcDateTime);
        await Reject(table, DatabaseNow, "datetimeoffset");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task CutoffMustBeTheSameOnEveryRow(int ticks)
    {
        using var table = Table(true); Add(table, DatabaseNow.AddSeconds(-2));
        Add(table, DatabaseNow.AddSeconds(-1), id: SecondId, cutoff: DatabaseNow.AddTicks(ticks));
        await Reject(table, DatabaseNow, "cutoff drifted");
    }

    [Theory]
    [InlineData(-8)]
    [InlineData(8)]
    public async Task CutoffRequiresDatabaseUtcOffset(int hours)
    {
        using var table = Table(true); Add(table, DatabaseNow, cutoff: DatabaseNow.ToOffset(TimeSpan.FromHours(hours)));
        await Reject(table, DatabaseNow, "cutoff must be UTC");
    }

    [Fact]
    public async Task EmptyReviewedPageIsAccepted()
    {
        using var table = Table(CurrentSchemaHasCutoff()); Assert.Empty(await Parse(table, DatabaseNow.AddYears(-1)));
    }

    [Theory]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    [InlineData((byte)255)]
    public async Task IneligibleAndUnknownStatusesRemainRejected(byte status)
    {
        using var table = Table(CurrentSchemaHasCutoff()); Add(table, DatabaseNow.AddMinutes(-1), status: status);
        await Reject(table, DatabaseNow, status == 255 ? "outside the protocol range" : "ineligible record");
    }

    [Theory]
    [InlineData("name")]
    [InlineData("case")]
    [InlineData("extra")]
    [InlineData("order")]
    public async Task SchemaDriftRemainsRejected(string kind)
    {
        using var table = Table(CurrentSchemaHasCutoff());
        switch (kind)
        {
            case "name": table.Columns[0].ColumnName = "DifferentId"; break;
            case "case": table.Columns[0].ColumnName = "retentionId"; break;
            case "extra": table.Columns.Add("Unreviewed", typeof(int)); break;
            case "order": table.Columns[0].SetOrdinal(1); break;
        }
        await Reject(table, DatabaseNow, kind == "extra" ? "column count" : "result schema");
    }

    [Fact]
    public async Task CutoffColumnAliasMustBeExact()
    {
        using var table = Table(true); table.Columns[21].ColumnName = "observedAt";
        await Reject(table, DatabaseNow, "result schema");
    }

    [Fact]
    public async Task MaximumPageBoundRemainsEnforced()
    {
        using var table = Table(CurrentSchemaHasCutoff());
        Add(table, DatabaseNow.AddSeconds(-2)); Add(table, DatabaseNow.AddSeconds(-1), id: SecondId);
        await Reject(table, DatabaseNow, "bounded page", pageSize: 1);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("decreasing-time")]
    [InlineData("decreasing-id")]
    [InlineData("after-equal")]
    [InlineData("after-older")]
    public async Task CursorViolationsRemainRejected(string kind)
    {
        using var table = Table(CurrentSchemaHasCutoff()); RetainedGitReferenceCursor? after = null;
        if (kind.StartsWith("after", StringComparison.Ordinal))
        {
            after = new(DatabaseNow, FirstId);
            Add(table, kind == "after-equal" ? DatabaseNow : DatabaseNow.AddTicks(-1));
        }
        else
        {
            Add(table, DatabaseNow, id: kind == "decreasing-id" ? SecondId : FirstId);
            Add(table, kind == "decreasing-time" ? DatabaseNow.AddTicks(-1) : DatabaseNow, id: FirstId);
        }
        await Reject(table, DatabaseNow, "stable cursor order", after: after);
    }

    [Fact]
    public async Task EqualTimestampUsesSqlGuidOrderingAfterCursor()
    {
        using var table = Table(CurrentSchemaHasCutoff()); Add(table, DatabaseNow, id: SecondId);
        var row = Assert.Single(await Parse(table, DatabaseNow, after: new(DatabaseNow, FirstId)));
        Assert.Equal(SecondId, row.Definition.RetentionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdditionalResultSetRemainsRejected(bool hasRow)
    {
        using var data = new DataSet();
        var first = Table(CurrentSchemaHasCutoff()); first.TableName = "First";
        var second = Table(CurrentSchemaHasCutoff()); second.TableName = "Second";
        if (hasRow) Add(first, DatabaseNow);
        data.Tables.Add(first); data.Tables.Add(second);
        await using var reader = data.CreateDataReader();
        var error = await Assert.ThrowsAsync<RetainedGitReferenceStoreUnavailableException>(() => ParseReader(reader, DatabaseNow));
        Assert.Contains("additional result set", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationStillPropagatesFromReader()
    {
        using var table = Table(CurrentSchemaHasCutoff()); Add(table, DatabaseNow);
        await using var reader = table.CreateDataReader(); using var canceled = new CancellationTokenSource();
        // Token identity is owned by the actual outer recovery budget, not DbDataReader.
        // Cancel inside the action so the real parser/reader still observes cancellation.
        var method = typeof(SqlServerRetainedGitReferenceStore).GetMethod("ExecuteWithDeadlockRetryAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        var store = new SqlServerRetainedGitReferenceStore("Server=127.0.0.1,1;Database=fixture;Encrypt=true;Pooling=false",
            new CodingAgent.Api.Configuration.AgentCommitRetentionOptions { CommandTimeoutSeconds = 15 });
        var calls = 0;
        Func<CancellationToken, Task<IReadOnlyList<RetainedGitReferenceSnapshot>>> action = token =>
        {
            calls++; canceled.Cancel(); return ParseReader(reader, DatabaseNow, token: token);
        };
        var task = Assert.IsAssignableFrom<Task<IReadOnlyList<RetainedGitReferenceSnapshot>>>(
            method.MakeGenericMethod(typeof(IReadOnlyList<RetainedGitReferenceSnapshot>)).Invoke(store, [action, canceled.Token]));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(1, calls);
        Assert.Equal(canceled.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData("guid")]
    [InlineData("status")]
    [InlineData("revision")]
    [InlineData("next-attempt")]
    public async Task ExistingTypedSnapshotAdmissionRemainsStrict(string kind)
    {
        using var table = Table(CurrentSchemaHasCutoff()); Add(table, DatabaseNow);
        table.Rows[0][kind switch { "guid" => 0, "status" => 12, "revision" => 13, _ => 15 }] = DBNull.Value;
        await Reject(table, DatabaseNow, "invalid");
    }

    [Fact]
    public void CheckedInProcedureHasDatabaseCutoffReceipt() => Assert.True(CurrentSchemaHasCutoff());

    [Theory]
    [InlineData("missing")]
    [InlineData("caller-clock")]
    [InlineData("fresh-clock")]
    [InlineData("alias")]
    [InlineData("due-predicate")]
    [InlineData("line-comment")]
    [InlineData("nested-comment")]
    [InlineData("string")]
    public void StartupRejectsMissingOrSpoofedActiveDatabaseCutoff(string kind)
    {
        var reviewed = WithCutoff(ReadProcedure());
        const string tail = "ManualRecoveryAt, @DatabaseNow AS ObservedAt\n    FROM agent.AgentRetainedGitReferences WITH (READPAST)\n    WHERE Status IN (0, 1)\n      AND NextAttemptAt <= @DatabaseNow";
        Assert.Contains(tail, reviewed, StringComparison.Ordinal);
        var definition = kind switch
        {
            "missing" => reviewed.Replace(Projection, "ManualRecoveryAt", StringComparison.Ordinal),
            "caller-clock" => reviewed.Replace(Projection, "ManualRecoveryAt, @Now AS ObservedAt", StringComparison.Ordinal),
            "fresh-clock" => reviewed.Replace(Projection, "ManualRecoveryAt, SYSUTCDATETIME() AS ObservedAt", StringComparison.Ordinal),
            "alias" => reviewed.Replace(Projection, "ManualRecoveryAt, @DatabaseNow AS DifferentTime", StringComparison.Ordinal),
            "due-predicate" => reviewed.Replace("NextAttemptAt <= @DatabaseNow", "NextAttemptAt <= @Now", StringComparison.Ordinal) + "\n-- NextAttemptAt <= @DatabaseNow",
            "line-comment" => reviewed.Replace(Projection, "ManualRecoveryAt", StringComparison.Ordinal) + "\n-- " + tail.Replace("\n", "\n-- ", StringComparison.Ordinal),
            "nested-comment" => reviewed.Replace(Projection, "ManualRecoveryAt", StringComparison.Ordinal) + "\n/* outer /* nested */ " + tail + " */",
            _ => reviewed.Replace(Projection, "ManualRecoveryAt", StringComparison.Ordinal) + "\nDECLARE @Diagnostic nvarchar(max) = N'" + tail + "';"
        };
        var errors = SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(Procedure, definition);
        Assert.Contains(errors, error => error.Contains("active database cutoff projection", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("reviewed")]
    [InlineData("comments")]
    [InlineData("brackets")]
    public void StartupAcceptsReviewedProjectionAndHarmlessFormatting(string kind)
    {
        var definition = WithCutoff(ReadProcedure());
        if (kind == "comments") definition = definition.Replace(Projection, "ManualRecoveryAt, /* explanation */ @DatabaseNow AS ObservedAt", StringComparison.Ordinal);
        if (kind == "brackets") definition = definition.Replace("AS ObservedAt", "AS [ObservedAt]", StringComparison.Ordinal);
        Assert.Empty(SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(Procedure, definition));
    }

    private static string ReadProcedure()
    {
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()).Replace("\r\n", "\n", StringComparison.Ordinal);
        var match = Regex.Match(schema, @"(?ms)^CREATE OR ALTER PROCEDURE agent\.ListReadyRetainedGitReferences\b.*?^GO\s*$");
        Assert.True(match.Success); return match.Value;
    }
    private static bool CurrentSchemaHasCutoff() => ReadProcedure().Contains(Projection, StringComparison.Ordinal);
    private static string WithCutoff(string definition) => definition.Contains(Projection, StringComparison.Ordinal)
        ? definition : definition.Replace("ManualRecoveryAt\n    FROM", Projection + "\n    FROM", StringComparison.Ordinal);

    private static DataTable Table(bool includeCutoff, Type? cutoffType = null)
    {
        var table = new DataTable(); foreach (var column in SnapshotSchema) table.Columns.Add(column.Name, column.Type);
        if (includeCutoff) table.Columns.Add("ObservedAt", cutoffType ?? typeof(DateTimeOffset)); return table;
    }
    private static void Add(DataTable table, DateTimeOffset readyAt, byte status = 0, Guid? id = null, object? cutoff = null)
    {
        var row = table.NewRow();
        object[] values = [id ?? FirstId, FirstId, FirstId, FirstId, FirstId, FirstId,
            new string('a', 64), "source:ready-clock", "refs/heads/retained-clock", new string('b', 40),
            DatabaseNow.AddDays(-1), DatabaseNow.AddDays(-2), status, 4L, 1, readyAt, DBNull.Value,
            DatabaseNow.AddMinutes(-1), status == 1 ? DatabaseNow.AddMinutes(-1) : DBNull.Value, DBNull.Value, DBNull.Value];
        for (var i = 0; i < values.Length; i++) row[i] = values[i];
        if (table.Columns.Contains("ObservedAt")) row[21] = cutoff ?? DatabaseNow; table.Rows.Add(row);
    }
    private static async Task<IReadOnlyList<RetainedGitReferenceSnapshot>> Parse(
        DataTable table, DateTimeOffset callerNow, int pageSize = 10, RetainedGitReferenceCursor? after = null)
    {
        await using var reader = table.CreateDataReader(); return await ParseReader(reader, callerNow, pageSize, after);
    }
    private static Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ParseReader(
        DbDataReader reader, DateTimeOffset callerNow, int pageSize = 10,
        RetainedGitReferenceCursor? after = null, CancellationToken token = default)
    {
        var method = typeof(SqlServerRetainedGitReferenceStore).GetMethod("ReadReadyPageAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task<IReadOnlyList<RetainedGitReferenceSnapshot>>>(
            method.Invoke(null, [reader, after, callerNow, pageSize, token]));
    }
    private static async Task Reject(DataTable table, DateTimeOffset callerNow, string reason,
        int pageSize = 10, RetainedGitReferenceCursor? after = null)
    {
        var error = await Assert.ThrowsAsync<RetainedGitReferenceStoreUnavailableException>(() => Parse(table, callerNow, pageSize, after));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }
}
