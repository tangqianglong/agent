using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using CodingAgent.Api.CommitRetention;

namespace CodingAgent.IntegrationTests;

public sealed class RetainedGitReferenceReceiptCardinalityTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandMustExposeAllRowsAndResultSets(bool health)
    {
        using var command = new ReceiptCommand([Receipt(health)]);
        await Execute(command, health);
        Assert.Equal(CommandBehavior.SequentialAccess, command.Behavior);
        Assert.Equal(1, command.ExecuteCalls);
        Assert.Equal(2, command.Reader!.ReadCalls);
        Assert.Equal(1, command.Reader.NextResultCalls);
        Assert.Equal(1, command.Reader.DisposeCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransitionPreservesBothCasOutcomes(bool transitioned)
    {
        using var command = new ReceiptCommand([Receipt(false, transitioned)]);
        Assert.Equal(transitioned, Assert.IsType<bool>(await Execute(command, false)));
        AssertDisposed(command);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthPreservesTypedReceiptAndNullableOldest(bool oldestPresent)
    {
        using var command = new ReceiptCommand([Receipt(true, oldestPresent)]);
        var result = Assert.IsType<RetainedGitReferenceHealthSnapshot>(await Execute(command, true));
        Assert.Equal(oldestPresent ? 2 : 0, result.ReadyCount);
        Assert.Equal(3, result.ManualRecoveryCount);
        Assert.Equal(oldestPresent ? Now.AddMinutes(-1) : (DateTimeOffset?)null, result.OldestReadyAt);
        Assert.Equal(Now, result.ObservedAt);
        AssertDisposed(command);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingReceiptRemainsUnavailable(bool health)
    {
        var table = Receipt(health); table.Rows.Clear();
        using var command = new ReceiptCommand([table]);
        await Reject(command, health, "no receipt");
    }

    [Theory]
    [InlineData(false, "duplicate")]
    [InlineData(true, "duplicate")]
    [InlineData(false, "different")]
    [InlineData(true, "different")]
    [InlineData(false, "invalid-second")]
    [InlineData(true, "invalid-second")]
    [InlineData(false, "false-first")]
    [InlineData(true, "false-first")]
    public async Task ExtraReceiptMustNotBeHiddenByProviderLimits(bool health, string kind)
    {
        using var command = new ReceiptCommand([ExtraRows(health, kind)]);
        await Reject(command, health, "multiple receipts");
        Assert.Equal(2, command.Reader!.ReadCalls);
        Assert.Equal(0, command.Reader.NextResultCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AdditionalResultEvenEmptyMustNotBeHidden(bool health, bool populated)
    {
        using var command = new ReceiptCommand([Receipt(health), ExtraResult(populated)]);
        await Reject(command, health, "additional result set");
        Assert.Equal(1, command.Reader!.NextResultCalls);
    }

    // The parser already rejects these when the provider exposes the complete response.
    // This control isolates command-level truncation from parser admission logic.
    [Theory]
    [InlineData(false, "rows")]
    [InlineData(true, "rows")]
    [InlineData(false, "empty-result")]
    [InlineData(true, "empty-result")]
    [InlineData(false, "populated-result")]
    [InlineData(true, "populated-result")]
    public async Task NonTruncatingProviderControlRejectsTheSameMalformedResponses(bool health, string kind)
    {
        DataTable[] tables = kind == "rows" ? [ExtraRows(health, "different")]
            : [Receipt(health), ExtraResult(kind == "populated-result")];
        using var command = new ReceiptCommand(tables, honorLimits: false);
        await Reject(command, health, kind == "rows" ? "multiple receipts" : "additional result set");
    }

    [Theory]
    [InlineData(false, "missing")]
    [InlineData(true, "missing")]
    [InlineData(false, "extra")]
    [InlineData(true, "extra")]
    [InlineData(false, "name")]
    [InlineData(true, "name")]
    [InlineData(false, "null")]
    [InlineData(true, "null")]
    [InlineData(false, "type")]
    [InlineData(true, "type")]
    [InlineData(true, "order")]
    public async Task FirstReceiptSchemaAndTypeAdmissionRemainStrict(bool health, string kind)
    {
        var table = Receipt(health);
        if (kind == "missing") table.Columns.RemoveAt(table.Columns.Count - 1);
        else if (kind == "extra") table.Columns.Add("Unexpected", typeof(int));
        else if (kind == "name") table.Columns[0].ColumnName = "Unexpected";
        else if (kind == "null") table.Rows[0][0] = DBNull.Value;
        else if (kind == "order") table.Columns[1].SetOrdinal(0);
        else
        {
            var wrong = table.Clone(); wrong.Columns[0].DataType = typeof(string);
            var values = table.Rows[0].ItemArray; values[0] = "not-a-typed-receipt";
            wrong.Rows.Add(values); table.Dispose(); table = wrong;
        }
        using var command = new ReceiptCommand([table]);
        await Reject(command, health, "invalid response");
        Assert.Equal(0, command.Reader!.NextResultCalls);
    }

    [Theory]
    [InlineData(false, "execute")]
    [InlineData(true, "execute")]
    [InlineData(false, "first-read")]
    [InlineData(true, "first-read")]
    [InlineData(false, "second-read")]
    [InlineData(true, "second-read")]
    [InlineData(false, "next-result")]
    [InlineData(true, "next-result")]
    public async Task CancellationIsForwardedAndOwnedReaderDisposed(bool health, string cancelAt)
    {
        using var source = new CancellationTokenSource();
        using var command = new ReceiptCommand([Receipt(health)]) { CancelAt = cancelAt, Cancellation = source };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Execute(command, health, source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal(source.Token, command.ExecuteToken);
        Assert.Equal(1, command.ExecuteCalls);
        if (cancelAt == "execute") Assert.Null(command.Reader);
        else
        {
            AssertDisposed(command);
            Assert.All(command.Reader!.Tokens, token => Assert.Equal(source.Token, token));
        }
    }

    [Theory]
    [InlineData(false, "execute")]
    [InlineData(true, "execute")]
    [InlineData(false, "first-read")]
    [InlineData(true, "first-read")]
    [InlineData(false, "second-read")]
    [InlineData(true, "second-read")]
    [InlineData(false, "next-result")]
    [InlineData(true, "next-result")]
    [InlineData(false, "dispose")]
    [InlineData(true, "dispose")]
    public async Task AcquisitionReadNextResultAndDisposalFailuresAreNotSuccess(bool health, string failAt)
    {
        using var command = new ReceiptCommand([Receipt(health)]) { FailAt = failAt };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(command, health));
        Assert.Same(command.Failure, error);
        Assert.Equal(1, command.ExecuteCalls);
        if (failAt == "execute") Assert.Null(command.Reader);
        else AssertDisposed(command);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthyReadForwardsTheSameTokenThroughAllAsyncSteps(bool health)
    {
        using var source = new CancellationTokenSource();
        using var command = new ReceiptCommand([Receipt(health)]);
        await Execute(command, health, source.Token);
        Assert.Equal(source.Token, command.ExecuteToken);
        Assert.Equal(3, command.Reader!.Tokens.Count);
        Assert.All(command.Reader.Tokens, token => Assert.Equal(source.Token, token));
        AssertDisposed(command);
    }

    private static DataTable Receipt(bool health, bool positive = true)
    {
        var table = new DataTable();
        if (!health)
        {
            table.Columns.Add("Transitioned", typeof(bool)); table.Rows.Add(positive); return table;
        }
        table.Columns.Add("ReadyCount", typeof(int)); table.Columns.Add("ManualRecoveryCount", typeof(int));
        table.Columns.Add("OldestReadyAt", typeof(DateTimeOffset)); table.Columns.Add("ObservedAt", typeof(DateTimeOffset));
        table.Rows.Add(positive ? 2 : 0, 3, positive ? Now.AddMinutes(-1) : DBNull.Value, Now); return table;
    }
    private static DataTable ExtraRows(bool health, string kind)
    {
        var table = Receipt(health, kind != "false-first");
        var values = table.Rows[0].ItemArray;
        if (kind == "different") values[0] = health ? 7 : false;
        if (kind == "invalid-second") values[0] = DBNull.Value;
        table.Rows.Add(values); return table;
    }
    private static DataTable ExtraResult(bool populated)
    {
        var table = new DataTable(); table.Columns.Add("Unexpected", typeof(string));
        if (populated) table.Rows.Add("extra-result"); return table;
    }
    private static async Task<object> Execute(DbCommand command, bool health, CancellationToken token = default)
    {
        var name = health ? "ExecuteHealthReceiptAsync" : "ExecuteTransitionReceiptAsync";
        var method = typeof(SqlServerRetainedGitReferenceStore).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var result = method.Invoke(null, [command, token]);
        if (health) return await Assert.IsAssignableFrom<Task<RetainedGitReferenceHealthSnapshot>>(result);
        return await Assert.IsAssignableFrom<Task<bool>>(result);
    }
    private static async Task Reject(ReceiptCommand command, bool health, string message)
    {
        var error = await Assert.ThrowsAsync<RetainedGitReferenceStoreUnavailableException>(() => Execute(command, health));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(1, command.ExecuteCalls); AssertDisposed(command);
    }
    private static void AssertDisposed(ReceiptCommand command)
    {
        Assert.NotNull(command.Reader); Assert.True(command.Reader.IsClosed); Assert.Equal(1, command.Reader.DisposeCalls);
    }

    // Models the documented limiting behavior, not a real SqlClient/TDS connection.
    // Full typed response tables remain the same across baseline/fixed execution.
    private sealed class ReceiptCommand(DataTable[] tables, bool honorLimits = true) : DbCommand
    {
        public CommandBehavior? Behavior { get; private set; }
        public CancellationToken ExecuteToken { get; private set; }
        public int ExecuteCalls { get; private set; }
        public RecordingReader? Reader { get; private set; }
        public string? CancelAt { get; init; }
        public CancellationTokenSource? Cancellation { get; init; }
        public string? FailAt { get; init; }
        public InvalidOperationException Failure { get; } = new("injected provider failure");
        private DataTable? limitedTable;
        public void Step(string name, CancellationToken token)
        {
            if (CancelAt == name) Cancellation!.Cancel();
            token.ThrowIfCancellationRequested();
            if (FailAt == name) throw Failure;
        }
        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            Behavior = behavior; ExecuteToken = cancellationToken; ExecuteCalls++;
            Step("execute", cancellationToken);
            var visible = tables;
            if (honorLimits && behavior.HasFlag(CommandBehavior.SingleRow))
            {
                limitedTable = tables[0].Clone();
                if (tables[0].Rows.Count > 0) limitedTable.ImportRow(tables[0].Rows[0]);
                visible = [limitedTable];
            }
            else if (honorLimits && behavior.HasFlag(CommandBehavior.SingleResult)) visible = [tables[0]];
            Reader = new RecordingReader(new DataTableReader(visible), this);
            return Task.FromResult<DbDataReader>(Reader);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { foreach (var table in tables) table.Dispose(); limitedTable?.Dispose(); }
            base.Dispose(disposing);
        }
        [AllowNull] public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object ExecuteScalar() => throw new NotSupportedException();
        public override void Cancel() => throw new NotSupportedException();
        public override void Prepare() => throw new NotSupportedException();
    }

    private sealed class RecordingReader(DbDataReader inner, ReceiptCommand owner) : DbDataReader
    {
        public int ReadCalls { get; private set; }
        public int NextResultCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public List<CancellationToken> Tokens { get; } = [];
        public override Task<bool> ReadAsync(CancellationToken token)
        {
            ReadCalls++; Tokens.Add(token); owner.Step(ReadCalls == 1 ? "first-read" : "second-read", token);
            return Task.FromResult(inner.Read());
        }
        public override Task<bool> NextResultAsync(CancellationToken token)
        {
            NextResultCalls++; Tokens.Add(token); owner.Step("next-result", token);
            return Task.FromResult(inner.NextResult());
        }
        public override ValueTask DisposeAsync()
        {
            DisposeCalls++; inner.Dispose();
            if (owner.FailAt == "dispose") return ValueTask.FromException(owner.Failure);
            return ValueTask.CompletedTask;
        }
        public override int Depth => inner.Depth;
        public override int FieldCount => inner.FieldCount;
        public override bool HasRows => inner.HasRows;
        public override bool IsClosed => inner.IsClosed;
        public override int RecordsAffected => inner.RecordsAffected;
        public override object this[int ordinal] => inner[ordinal];
        public override object this[string name] => inner[name];
        public override bool Read() => throw new NotSupportedException();
        public override bool NextResult() => throw new NotSupportedException();
        public override void Close() => inner.Close();
        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
        public override long GetBytes(int ordinal, long offset, byte[]? buffer, int bufferOffset, int length) => inner.GetBytes(ordinal, offset, buffer, bufferOffset, length);
        public override char GetChar(int ordinal) => inner.GetChar(ordinal);
        public override long GetChars(int ordinal, long offset, char[]? buffer, int bufferOffset, int length) => inner.GetChars(ordinal, offset, buffer, bufferOffset, length);
        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);
        public override T GetFieldValue<T>(int ordinal) => inner.GetFieldValue<T>(ordinal);
        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
        public override string GetName(int ordinal) => inner.GetName(ordinal);
        public override int GetOrdinal(string name) => inner.GetOrdinal(name);
        public override string GetString(int ordinal) => inner.GetString(ordinal);
        public override object GetValue(int ordinal) => inner.GetValue(ordinal);
        public override int GetValues(object[] values) => inner.GetValues(values);
        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
        public override IEnumerator GetEnumerator() => ((IEnumerable)inner).GetEnumerator();
    }
}
