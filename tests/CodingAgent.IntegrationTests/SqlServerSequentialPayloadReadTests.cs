using System.Collections;
using System.Data;
using System.Data.Common;
using System.Text;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerSequentialPayloadReadTests
{
    internal static readonly Guid JobId = Guid.Parse("861242ef-c734-4583-a7d8-8257cc932458");
    internal static readonly Guid ParentId = Guid.Parse("973456ac-88fa-4969-b3e1-0989b8896429");
    internal static readonly DateTimeOffset Issued = new(2026, 9, 8, 11, 0, 0, TimeSpan.Zero);
    internal static readonly string Tenant = new('a', 64);
    internal static readonly string Principal = new('b', 64);
    internal static readonly string Key = new('c', 64);
    internal static readonly string Request = new('d', 64);
    internal const string Payload = "{\"note\":\"\u4f60\u597d\ud83d\ude00\",\"attempt\":2}";

    [Theory]
    [InlineData(AgentJobStatus.Running, false)]
    [InlineData(AgentJobStatus.Running, true)]
    [InlineData(AgentJobStatus.ApprovalIntegrating, false)]
    [InlineData(AgentJobStatus.ApprovalIntegrating, true)]
    [InlineData(AgentJobStatus.Rejecting, false)]
    [InlineData(AgentJobStatus.Rejecting, true)]
    public async Task Claim_ForwardOnlyReaderPreservesEveryHealthyField(AgentJobStatus status, bool optional)
    {
        using var table = ClaimTable();
        table.Rows[0][3] = (byte)status;
        table.Rows[0][10] = optional;
        if (optional)
        {
            table.Rows[0][11] = ParentId;
            table.Rows[0][12] = Key;
            table.Rows[0][13] = Request;
        }
        using var ordinary = table.CreateDataReader();
        var expected = await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(ordinary, CancellationToken.None);
        Assert.NotNull(expected);
        Assert.Equal(JobId, expected.JobId);
        Assert.Equal(new AgentResourceOwner(Tenant, Principal), expected.Owner);
        Assert.Equal(status, expected.Status);
        Assert.Equal(Payload, expected.Payload);
        Assert.Equal("worker-530", expected.LeaseOwner);
        Assert.Equal(41, expected.PreviousFencingToken);
        Assert.Equal(42, expected.FencingToken);
        Assert.Equal(Issued, expected.LeaseIssuedAt);
        Assert.Equal(Issued.AddSeconds(30), expected.LeaseExpiresAt);
        Assert.Equal(optional, expected.CancellationRequested);
        Assert.Equal(optional ? ParentId : (Guid?)null, expected.ParentJobId);
        Assert.Equal(optional ? new AgentJobDecisionIdempotency(Key, Request) : null, expected.DecisionIdempotency);
        using var strict = new StrictSequentialPayloadReader(table.CreateDataReader());
        var actual = await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, CancellationToken.None);
        Assert.Equal(expected, actual);
        Assert.Equal(1, strict.TextDisposeCount);
        Assert.Equal(Payload.Length, strict.CharactersRead);
        Assert.False(strict.IsClosed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    public async Task Claim_RequiredNullStillHasExactProtocolFailure(int ordinal)
    {
        using var table = ClaimTable();
        table.Rows[0][ordinal] = DBNull.Value;
        using var ordinary = table.CreateDataReader();
        var expected = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(ordinary, CancellationToken.None));
        using var strict = new StrictSequentialPayloadReader(table.CreateDataReader());
        var actual = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, CancellationToken.None));
        Assert.Equal(expected.Message, actual.Message);
        Assert.Null(actual.InnerException);
        Assert.Equal(ordinal > 4 ? 1 : 0, strict.TextDisposeCount);
    }

    [Theory]
    [InlineData("empty-job")]
    [InlineData("owner")]
    [InlineData("status")]
    [InlineData("lease-owner")]
    [InlineData("fence")]
    [InlineData("expiry")]
    [InlineData("parent")]
    [InlineData("decision-half")]
    [InlineData("decision-case")]
    public async Task Claim_InvalidSemanticsRemainFailClosed(string shape)
    {
        using var table = ClaimTable();
        var row = table.Rows[0];
        switch (shape)
        {
            case "empty-job": row[0] = Guid.Empty; break;
            case "owner": row[1] = new string('A', 64); break;
            case "status": row[3] = byte.MaxValue; break;
            case "lease-owner": row[5] = " "; break;
            case "fence": row[7] = 99L; break;
            case "expiry": row[9] = Issued; break;
            case "parent": row[11] = Guid.Empty; break;
            case "decision-half": row[12] = Key; break;
            case "decision-case": row[12] = new string('C', 64); row[13] = Request; break;
        }
        using var ordinary = table.CreateDataReader();
        var expected = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(ordinary, CancellationToken.None));
        using var strict = new StrictSequentialPayloadReader(table.CreateDataReader());
        var actual = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, CancellationToken.None));
        Assert.Equal(expected.Message, actual.Message);
        Assert.Null(actual.InnerException);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("extra-row")]
    [InlineData("extra-result")]
    [InlineData("empty-extra-result")]
    [InlineData("column-name")]
    [InlineData("column-type")]
    public async Task Claim_MetadataAndCardinalityStayStrict(string shape)
    {
        using var table = ClaimTable();
        if (shape is "empty" or "empty-extra-result") table.Rows.Clear();
        if (shape == "extra-row") table.ImportRow(table.Rows[0]);
        if (shape == "column-name") table.Columns[4].ColumnName = "wrong";
        if (shape == "column-type")
        {
            table.Columns.RemoveAt(7);
            var column = table.Columns.Add("FencingToken", typeof(int));
            column.SetOrdinal(7);
        }
        using var extra = new DataTable();
        using var strict = new StrictSequentialPayloadReader(
            new DataTableReader(shape.Contains("extra-result", StringComparison.Ordinal) ? [table, extra] : [table]));
        if (shape == "empty")
            Assert.Null(await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, CancellationToken.None));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, CancellationToken.None));
        Assert.Equal(shape is "extra-row" or "extra-result" ? 1 : 0, strict.TextDisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_Utf8EnvelopeAndStreamDisposalRemainStrict(bool oversized)
    {
        using var table = ClaimTable();
        using var strict = new StrictSequentialPayloadReader(table.CreateDataReader());
        var limit = new UTF8Encoding(false, true).GetByteCount(Payload) - (oversized ? 1 : 0);
        if (oversized)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, CancellationToken.None, limit));
            Assert.Contains("UTF-8 byte limit", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Payload, error.Message, StringComparison.Ordinal);
        }
        else
            Assert.Equal(Payload, (await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, CancellationToken.None, limit))!.Payload);
        Assert.Equal(1, strict.TextDisposeCount);
        Assert.False(strict.IsClosed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_TextReadFailureDisposesStreamWithoutRewritingException(bool cancellation)
    {
        using var source = new CancellationTokenSource();
        if (cancellation) source.Cancel();
        Exception expected = cancellation ? new OperationCanceledException(source.Token) : new IOException("synthetic read failure");
        using var table = ClaimTable();
        using var strict = new StrictSequentialPayloadReader(table.CreateDataReader()) { TextReadFailure = expected };
        var actual = await Record.ExceptionAsync(() =>
            SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, CancellationToken.None));
        Assert.Same(expected, actual);
        Assert.Equal(1, strict.TextDisposeCount);
        Assert.False(strict.IsClosed);
    }

    [Fact]
    public async Task Claim_PreCancelledDoesNotReadPayloadOrOwnReader()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        using var table = ClaimTable();
        using var strict = new StrictSequentialPayloadReader(table.CreateDataReader());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(strict, source.Token));
        Assert.Equal(0, strict.CharactersRead);
        Assert.Equal(0, strict.TextDisposeCount);
        Assert.False(strict.IsClosed);
    }

    [Fact]
    public void Fixture_RejectsBackwardAccessAndAdvancingWithOpenTextReader()
    {
        using var table = ClaimTable();
        using var strict = new StrictSequentialPayloadReader(table.CreateDataReader());
        Assert.True(strict.Read());
        Assert.False(strict.IsDBNull(1));
        Assert.Equal(Tenant, strict.GetString(1));
        Assert.Throws<InvalidOperationException>(() => strict.GetGuid(0));
        Assert.Equal("JobId", strict.GetName(0));
        Assert.Equal(typeof(Guid), strict.GetFieldType(0));
        using (strict.GetTextReader(4))
        {
            Assert.Throws<InvalidOperationException>(() => strict.GetString(5));
            Assert.Throws<InvalidOperationException>(() => strict.Read());
            Assert.Throws<InvalidOperationException>(() => strict.NextResult());
        }
        Assert.Equal("worker-530", strict.GetString(5));
        Assert.False(strict.Read());
    }

    internal static DataTable ClaimTable()
    {
        var table = new DataTable();
        foreach (var (name, type) in new (string, Type)[]
        {
            ("JobId", typeof(Guid)), ("TenantIdSha256", typeof(string)), ("PrincipalIdSha256", typeof(string)),
            ("Status", typeof(byte)), ("Payload", typeof(string)), ("LeaseOwner", typeof(string)),
            ("PreviousFencingToken", typeof(long)), ("FencingToken", typeof(long)),
            ("LeaseIssuedAt", typeof(DateTimeOffset)), ("LeaseExpiresAt", typeof(DateTimeOffset)),
            ("CancellationRequested", typeof(bool)), ("ParentJobId", typeof(Guid)),
            ("DecisionIdempotencyKeyHash", typeof(string)), ("DecisionIdempotencyRequestHash", typeof(string))
        }) table.Columns.Add(name, type);
        table.Rows.Add(JobId, Tenant, Principal, (byte)AgentJobStatus.Running, Payload, "worker-530",
            41L, 42L, Issued, Issued.AddSeconds(30), false, DBNull.Value, DBNull.Value, DBNull.Value);
        return table;
    }
}

// Executable application contract double, not a SqlClient/network memory simulation.
internal sealed class StrictSequentialPayloadReader(DbDataReader inner) : DbDataReader
{
    private int _ordinal = -1;
    private bool _textActive;
    public int TextDisposeCount { get; private set; }
    public int CharactersRead { get; private set; }
    public Exception? TextReadFailure { get; init; }
    private void Access(int ordinal)
    {
        if (_textActive || ordinal < _ordinal)
            throw new InvalidOperationException("Fixture detected non-sequential access or an undisposed text reader.");
        _ordinal = ordinal;
    }
    private void Advance()
    {
        if (_textActive) throw new InvalidOperationException("Fixture detected row advance with active text reader.");
        _ordinal = -1;
    }
    public override bool Read() { Advance(); return inner.Read(); }
    public override bool NextResult() { Advance(); return inner.NextResult(); }
    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Read());
    }
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NextResult());
    }
    public override TextReader GetTextReader(int ordinal)
    {
        Access(ordinal);
        var text = inner.GetTextReader(ordinal);
        _textActive = true;
        return new TrackedTextReader(this, text);
    }
    public override bool IsDBNull(int ordinal) { Access(ordinal); return inner.IsDBNull(ordinal); }
    public override object GetValue(int ordinal) { Access(ordinal); return inner.GetValue(ordinal); }
    public override T GetFieldValue<T>(int ordinal) { Access(ordinal); return inner.GetFieldValue<T>(ordinal); }
    public override Guid GetGuid(int ordinal) => GetFieldValue<Guid>(ordinal);
    public override string GetString(int ordinal) => GetFieldValue<string>(ordinal);
    public override byte GetByte(int ordinal) => GetFieldValue<byte>(ordinal);
    public override bool GetBoolean(int ordinal) => GetFieldValue<bool>(ordinal);
    public override short GetInt16(int ordinal) => GetFieldValue<short>(ordinal);
    public override int GetInt32(int ordinal) => GetFieldValue<int>(ordinal);
    public override long GetInt64(int ordinal) => GetFieldValue<long>(ordinal);
    public override char GetChar(int ordinal) => GetFieldValue<char>(ordinal);
    public override decimal GetDecimal(int ordinal) => GetFieldValue<decimal>(ordinal);
    public override double GetDouble(int ordinal) => GetFieldValue<double>(ordinal);
    public override float GetFloat(int ordinal) => GetFieldValue<float>(ordinal);
    public override DateTime GetDateTime(int ordinal) => GetFieldValue<DateTime>(ordinal);
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public override int GetValues(object[] values)
    {
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++) values[i] = GetValue(i);
        return count;
    }
    public override string GetName(int ordinal) => inner.GetName(ordinal);
    public override int GetOrdinal(string name) => inner.GetOrdinal(name);
    public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);
    public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
    public override int FieldCount => inner.FieldCount;
    public override bool HasRows => inner.HasRows;
    public override bool IsClosed => inner.IsClosed;
    public override int Depth => inner.Depth;
    public override int RecordsAffected => inner.RecordsAffected;
    public override object this[int ordinal] => GetValue(ordinal);
    public override object this[string name] => GetValue(GetOrdinal(name));
    public override IEnumerator GetEnumerator() => new DbEnumerator(this);
    public override void Close() => inner.Close();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }

    private sealed class TrackedTextReader(StrictSequentialPayloadReader owner, TextReader text) : TextReader
    {
        private bool _disposed;
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (owner.TextReadFailure is { } failure) throw failure;
            var count = await text.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);
            owner.CharactersRead += count;
            return count;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                text.Dispose();
                owner._textActive = false;
                owner.TextDisposeCount++;
            }
            base.Dispose(disposing);
        }
    }
}
