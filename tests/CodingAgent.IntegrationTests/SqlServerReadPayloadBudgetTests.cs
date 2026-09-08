using System.Collections;
using System.Data.Common;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerReadPayloadBudgetTests
{
    private const string Canary = "PRIVATE_AGGREGATE_531";
    private static readonly Guid JobId = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void Defaults_ArePositiveFiniteAndIndependentOfPerValueLimits()
    {
        var options = new AgentJobOptions();
        Assert.Equal(64_000_000, options.MaxReadPayloadUtf8Bytes);
        Assert.Equal(256_000_000, AgentJobOptions.MaximumConfiguredReadPayloadUtf8Bytes);
        Assert.Equal(8_000_000, options.MaxJobPayloadUtf8Bytes);
        Assert.Equal(1_000_000, options.MaxEventPayloadUtf8Bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(256_000_001)]
    [InlineData(int.MaxValue)]
    public void InvalidLimits_FailDuringConstructionWithoutSqlOrFilesystemAccess(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SqlAgentJobPayloadReadBudget(limit));
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => Store(Configuration(limit)));
        Assert.Contains("MaxReadPayloadUtf8Bytes", error.Message, StringComparison.Ordinal);
        var explicitError = Assert.Throws<ArgumentOutOfRangeException>(() =>
            Store(Configuration(100), options: new AgentJobOptions { MaxReadPayloadUtf8Bytes = limit }));
        Assert.Contains("MaxReadPayloadUtf8Bytes", explicitError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(256_000_000)]
    public void ValidLimits_DoNotAllocateTheConfiguredCapacity(int limit)
    {
        var budget = new SqlAgentJobPayloadReadBudget(limit);
        Assert.Equal(limit, budget.RemainingUtf8Bytes);
        _ = Store(Configuration(limit));
    }

    [Theory]
    [InlineData("ascii", false)]
    [InlineData("unicode", false)]
    [InlineData("escaped", false)]
    [InlineData("whitespace", false)]
    [InlineData("ascii", true)]
    [InlineData("unicode", true)]
    [InlineData("escaped", true)]
    [InlineData("whitespace", true)]
    public async Task ActualEventBatch_ExactTotalRetainsCompleteOrderedResults(string shape, bool reverse)
    {
        var payload = Payload(shape);
        var store = Store(Configuration(Bytes(payload) * 3));
        using var reader = new RowsReader((31, payload), (20, payload), (9, payload));
        var result = await store.ReadEventBatchAsync(reader, JobId, reverse, CancellationToken.None);
        Assert.Equal(reverse ? new long[] { 9, 20, 31 } : [31, 20, 9], result.Select(e => e.Sequence));
        Assert.All(result, e => { Assert.Equal(JobId, e.JobId); Assert.Equal(Canary, e.Progress.Message); });
        Assert.Equal(4, reader.RowReadCalls);
        Assert.All(reader.TextReaders, r => Assert.True(r.WasDisposed));
        Assert.False(reader.IsClosed);
    }

    [Theory]
    [InlineData("ascii")]
    [InlineData("unicode")]
    [InlineData("escaped")]
    [InlineData("whitespace")]
    public async Task ActualEventBatch_OneByteOverTotalRejectsWithoutReturningOrReadingLaterRows(string shape)
    {
        var payload = Payload(shape);
        var logger = new RecordingLogger();
        var store = Store(Configuration(Bytes(payload) * 3 - 1), logger);
        using var reader = new RowsReader((10, payload), (11, payload), (12, payload), (13, payload));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ReadEventBatchAsync(reader, JobId, false, CancellationToken.None));
        Assert.Equal($"SQL agent job event {JobId}/12 contains an invalid payload.", error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(3, reader.RowReadCalls);
        Assert.Equal(3, reader.TextReaders.Count);
        Assert.All(reader.TextReaders, r => Assert.True(r.WasDisposed));
        Assert.False(reader.IsClosed);
        Assert.Single(logger.Rows);
        Assert.All(logger.Rows, r => { Assert.DoesNotContain(Canary, r.Message, StringComparison.Ordinal); Assert.Null(r.Exception); });
    }

    [Fact]
    public async Task ManySmallRows_CannotResetTheBudgetAtEachRow()
    {
        var payload = Payload("ascii");
        var store = Store(Configuration(Bytes(payload) * 8));
        using var reader = new RowsReader(Enumerable.Range(1, 100).Select(i => ((long)i, payload)).ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadEventBatchAsync(reader, JobId, false, CancellationToken.None));
        Assert.Equal(9, reader.RowReadCalls);
        Assert.Equal(0, reader.TextReaders[^1].ReadCalls);
        Assert.All(reader.TextReaders, r => Assert.True(r.WasDisposed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedJobAndEventQueryBudget_DoesNotResetAtAReaderBoundary(bool exact)
    {
        const string jobWire = "{\"future\":\"汉🙂\"}";
        var eventWire = Payload("unicode");
        var budget = new SqlAgentJobPayloadReadBudget(Bytes(jobWire) + Bytes(eventWire) - (exact ? 0 : 1));
        var store = Store(Configuration(1_000_000));
        var readPayload = typeof(SqlServerAgentJobStore).GetMethod("ReadPayloadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<DbDataReader, int, Guid, long?, CancellationToken, SqlAgentJobPayloadReadBudget, ValueTask<string>>>(store);
        using var jobs = new RowsReader((1, jobWire));
        Assert.True(await jobs.ReadAsync());
        Assert.Equal(jobWire, await readPayload(jobs, 1, JobId, null, CancellationToken.None, budget));
        Assert.Equal(Bytes(eventWire) - (exact ? 0 : 1), budget.RemainingUtf8Bytes);
        Assert.True(jobs.TextReaders.Single().WasDisposed);
        using var events = new RowsReader((7, eventWire));
        if (exact)
        {
            Assert.Single(await store.ReadEventBatchAsync(events, JobId, true, CancellationToken.None, budget));
            Assert.Equal(0, budget.RemainingUtf8Bytes);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadEventBatchAsync(events, JobId, true, CancellationToken.None, budget));
        }
    }

    [Theory]
    [InlineData("x")]
    [InlineData("é")]
    [InlineData("汉")]
    [InlineData("🙂")]
    [InlineData("汉🙂xé")]
    public async Task Budget_ChargesStrictUtf8AcrossSingleCharacterChunks(string token)
    {
        var value = string.Concat(Enumerable.Repeat(token, 50));
        var budget = new SqlAgentJobPayloadReadBudget(Bytes(value) * 2);
        using var first = new ChunkReader(value);
        using var second = new ChunkReader(value);
        Assert.Equal(value, await budget.ReadAsync(first, 10_000, CancellationToken.None));
        Assert.Equal(Bytes(value), budget.RemainingUtf8Bytes);
        Assert.Equal(value, await budget.ReadAsync(second, 10_000, CancellationToken.None));
        Assert.Equal(0, budget.RemainingUtf8Bytes);
        Assert.False(first.WasDisposed); // Budget does not own caller's stream.
        using var next = new ChunkReader("not-read");
        await Assert.ThrowsAsync<JsonException>(async () => await budget.ReadAsync(next, 10_000, CancellationToken.None));
        Assert.Equal(0, next.ReadCalls);
    }

    [Fact]
    public async Task AdmissionFailure_IsPoisonedRatherThanReusingUnchargedPartialBytes()
    {
        var budget = new SqlAgentJobPayloadReadBudget(2);
        using var large = new ChunkReader("汉" + new string('x', 20_000));
        await Assert.ThrowsAsync<JsonException>(async () => await budget.ReadAsync(large, 100_000, CancellationToken.None));
        Assert.Equal(1, large.CharactersRead);
        using var small = new ChunkReader("x");
        await Assert.ThrowsAsync<JsonException>(async () => await budget.ReadAsync(small, 100_000, CancellationToken.None));
        Assert.Equal(0, small.ReadCalls);
        Assert.Throws<JsonException>(() => budget.Admit("x"));
    }

    [Theory]
    [InlineData("high")]
    [InlineData("low")]
    public void ClaimPayloadCharge_RejectsMalformedUtf16WithoutReplacementCounting(string shape)
    {
        var malformed = shape == "high" ? new string((char)0xd800, 1) : new string((char)0xdc00, 1);
        Assert.Throws<EncoderFallbackException>(() => new UTF8Encoding(false, true).GetByteCount(malformed));
        var budget = new SqlAgentJobPayloadReadBudget(100);
        var error = Assert.Throws<JsonException>(() => budget.Admit(malformed));
        Assert.Null(error.InnerException);
        Assert.Throws<JsonException>(() => budget.Admit("x"));
    }

    [Fact]
    public async Task PerValueCap_RemainsStrictEvenWhenAggregateAllowsTheBatch()
    {
        var payload = Payload("unicode");
        var options = new AgentJobOptions { MaxReadPayloadUtf8Bytes = Bytes(payload) * 10, MaxEventPayloadUtf8Bytes = Bytes(payload) - 1 };
        var store = Store(Configuration(1), options: options);
        using var reader = new RowsReader((1, payload));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadEventBatchAsync(reader, JobId, false, CancellationToken.None));
        Assert.Equal(1, reader.RowReadCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveStore_CapturesOptionsAndEachOperationGetsAnIndependentBudget(bool explicitOptions)
    {
        var payload = Payload("ascii");
        var configuration = Configuration(Bytes(payload));
        var options = explicitOptions ? new AgentJobOptions { MaxReadPayloadUtf8Bytes = Bytes(payload) } : null;
        var store = Store(configuration, options: options);
        configuration["AgentJobs:MaxReadPayloadUtf8Bytes"] = "1";
        if (options is not null) options.MaxReadPayloadUtf8Bytes = 1;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var reader = new RowsReader((1, payload));
            Assert.Single(await store.ReadEventBatchAsync(reader, JobId, false, CancellationToken.None));
        }
        using var over = new RowsReader((1, payload), (2, payload));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadEventBatchAsync(over, JobId, false, CancellationToken.None));
        using var recovered = new RowsReader((3, payload));
        Assert.Single(await store.ReadEventBatchAsync(recovered, JobId, false, CancellationToken.None));
    }

    [Fact]
    public async Task PreCancelledOperation_DoesNotRead()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var reader = new RowsReader((1, Payload("ascii")));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Store(Configuration(100_000)).ReadEventBatchAsync(reader, JobId, false, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, reader.RowReadCalls);
        Assert.False(reader.IsClosed);
    }

    [Fact]
    public async Task CancellationAfterRowRead_IsObservedEvenWhenTheProviderReturnsARow()
    {
        using var cancellation = new CancellationTokenSource();
        using var reader = new RowsReader((1, Payload("ascii"))) { AfterRowRead = cancellation.Cancel };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Store(Configuration(100_000)).ReadEventBatchAsync(reader, JobId, false, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Empty(reader.TextReaders);
    }

    [Fact]
    public async Task CancellationAtEndOfRows_DoesNotReturnSuccessAfterCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var reader = new RowsReader() { AfterRowRead = cancellation.Cancel };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Store(Configuration(100_000)).ReadEventBatchAsync(reader, JobId, false, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Empty(reader.TextReaders);
    }

    [Fact]
    public async Task CancellationDuringPayloadRead_DisposesOnlyThePayloadStream()
    {
        using var cancellation = new CancellationTokenSource();
        using var reader = new RowsReader((1, Payload("ascii"))) { AfterTextRead = cancellation.Cancel };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Store(Configuration(100_000)).ReadEventBatchAsync(reader, JobId, false, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.True(reader.TextReaders.Single().WasDisposed);
        Assert.False(reader.IsClosed);
        Assert.All(reader.Tokens, token => Assert.Equal(cancellation.Token, token));
    }

    [Fact]
    public async Task StreamIoFailure_IsNotRetriedAndFreshOperationCanRecover()
    {
        var failure = new IOException("fixture-stream-failure");
        var store = Store(Configuration(100_000));
        using var reader = new RowsReader((1, Payload("ascii"))) { TextFailure = failure };
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => store.ReadEventBatchAsync(reader, JobId, false, CancellationToken.None)));
        Assert.Equal(1, reader.TextReaders.Single().ReadCalls);
        Assert.True(reader.TextReaders.Single().WasDisposed);
        Assert.False(reader.IsClosed);
        using var recovered = new RowsReader((2, Payload("ascii")));
        Assert.Single(await store.ReadEventBatchAsync(recovered, JobId, false, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidJsonRemainsFailClosedAndSanitized()
    {
        var logger = new RecordingLogger();
        using var reader = new RowsReader((1, "{\"private\":\"" + Canary));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store(Configuration(100_000), logger).ReadEventBatchAsync(reader, JobId, false, CancellationToken.None));
        Assert.DoesNotContain(Canary, error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
        Assert.Single(logger.Rows);
        Assert.All(logger.Rows, r => { Assert.DoesNotContain(Canary, r.Message, StringComparison.Ordinal); Assert.Null(r.Exception); });
    }

    [Fact]
    public async Task EmptyResult_StillSucceedsAtExactExhaustionWithoutInventingARow()
    {
        var budget = new SqlAgentJobPayloadReadBudget(1);
        budget.Admit("x");
        using var reader = new RowsReader();
        Assert.Empty(await Store(Configuration(1)).ReadEventBatchAsync(reader, JobId, true, CancellationToken.None, budget));
        Assert.Equal(1, reader.RowReadCalls);
    }

    [Fact]
    public void SourceWiring_OneBudgetSpansEachSqlReadOperationWithoutChangingQueryCardinality()
    {
        var root = Directory.GetParent(Path.GetDirectoryName(SqlServerAgentJobStoreDatabase.FindSchemaScript())!)!.FullName;
        var source = File.ReadAllText(Path.Combine(root, "src", "CodingAgent.Api", "Jobs", "SqlServerAgentJobStore.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var snapshot = Method(source, "private async Task<IReadOnlyList<AgentJobSnapshot>> LoadSnapshotsAsync(");
        Assert.Single(Regex.Matches(snapshot, Regex.Escape("new SqlAgentJobPayloadReadBudget(_maxReadPayloadUtf8Bytes)")));
        Assert.Equal(2, Regex.Matches(snapshot, @"ReadPayloadAsync\([^\n]+cancellationToken, budget\)").Count);
        var single = Method(source, "public async Task<AgentJobSnapshot?> LoadJobAsync(");
        Assert.Contains("ReadPayloadAsync(reader, 3, jobId, sequence: null, cancellationToken, budget)", single, StringComparison.Ordinal);
        Assert.Contains("LoadRecentEventsAsync(connection, jobId, _maxEventsPerJob, cancellationToken, budget)", single, StringComparison.Ordinal);
        var claim = Method(source, "private async Task<AgentJobLease> MaterializeClaimedLeaseAsync(");
        Assert.True(claim.IndexOf("budget.Admit(response.Payload)", StringComparison.Ordinal) < claim.IndexOf("DeserializeJob(", StringComparison.Ordinal));
        Assert.Contains("cancellationToken,\n            budget)", claim, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(source, Regex.Escape("Math.Min(_maxJobPayloadUtf8Bytes, _maxReadPayloadUtf8Bytes)")).Count);
        Assert.Contains("ReadEventBatchAsync(reader, jobId, reverse: false, cancellationToken)", Method(source, "private async Task<IReadOnlyList<AgentJobEvent>> LoadEventsAfterAsync("), StringComparison.Ordinal);
        Assert.Contains("ReadEventBatchAsync(reader, jobId, reverse: true, cancellationToken, budget)", Method(source, "private async Task<IReadOnlyList<AgentJobEvent>> LoadRecentEventsAsync("), StringComparison.Ordinal);
    }

    private static string Method(string source, string signature)
    {
        var start = source.IndexOf("    " + signature, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var next = Regex.Match(source[(start + 4 + signature.Length)..], @"\n    (?:public|private|internal) ");
        Assert.True(next.Success);
        return source.Substring(start, 4 + signature.Length + next.Index);
    }

    private static int Bytes(string value) => Encoding.UTF8.GetByteCount(value);
    private static string Payload(string shape)
    {
        var wire = JsonSerializer.Serialize(new AgentJobEvent
        {
            JobId = Guid.Empty,
            Sequence = 999,
            Progress = new AgentRunProgress { Message = Canary, EventType = "log", Timestamp = DateTimeOffset.Parse("2026-09-08T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture) }
        }, Options);
        return shape switch
        {
            "ascii" => wire,
            "unicode" => "{\"future\":\"汉🙂é\"," + wire[1..],
            "escaped" => "{\"future\":\"\\u0061\\u0062\"," + wire[1..],
            "whitespace" => " \r\n\t" + wire + "\r\n ",
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
    }

    private static IConfigurationRoot Configuration(int limit) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:CodingAgent"] = "Server=unopened.invalid;Database=NoDatabaseAccess;Integrated Security=true;Connect Timeout=1",
        ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false",
        ["AgentJobs:MaxReadPayloadUtf8Bytes"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
    }).Build();

    private static SqlServerAgentJobStore Store(IConfiguration configuration, RecordingLogger? logger = null, AgentJobOptions? options = null) =>
        SqlServerAgentJobStore.CreateReadOnly(configuration,
            new FileAgentJobStore(Path.Combine(Path.GetTempPath(), "sql-budget-531-unopened"), NullLogger<FileAgentJobStore>.Instance),
            logger ?? new RecordingLogger(), options);

    private sealed class RecordingLogger : ILogger<SqlServerAgentJobStore>
    {
        public List<(string Message, Exception? Exception)> Rows { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Rows.Add((formatter(state, exception), exception));
    }

    private sealed class ChunkReader(string value) : TextReader
    {
        public int ReadCalls { get; private set; }
        public int CharactersRead { get; private set; }
        public bool WasDisposed { get; private set; }
        public Action? AfterRead { get; init; }
        public Exception? Failure { get; init; }
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) return ValueTask.FromException<int>(Failure);
            var count = Math.Min(1, Math.Min(buffer.Length, value.Length - CharactersRead));
            value.AsMemory(CharactersRead, count).CopyTo(buffer);
            CharactersRead += count;
            AfterRead?.Invoke();
            return ValueTask.FromResult(count);
        }
        protected override void Dispose(bool disposing) { if (disposing) WasDisposed = true; base.Dispose(disposing); }
    }

    private sealed class RowsReader(params (long Sequence, string Payload)[] rows) : DbDataReader
    {
        private int _index = -1;
        private bool _closed;
        public int RowReadCalls { get; private set; }
        public List<ChunkReader> TextReaders { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public Action? AfterRowRead { get; init; }
        public Action? AfterTextRead { get; init; }
        public Exception? TextFailure { get; init; }
        public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            RowReadCalls++; Tokens.Add(cancellationToken);
            Assert.All(TextReaders, reader => Assert.True(reader.WasDisposed));
            _index++; AfterRowRead?.Invoke();
            return Task.FromResult(_index < rows.Length);
        }
        public override TextReader GetTextReader(int ordinal)
        {
            Assert.Equal(1, ordinal);
            var reader = new ChunkReader(rows[_index].Payload) { AfterRead = AfterTextRead, Failure = TextFailure };
            TextReaders.Add(reader); return reader;
        }
        public override long GetInt64(int ordinal) { Assert.Equal(0, ordinal); return rows[_index].Sequence; }
        public override bool IsClosed => _closed;
        protected override void Dispose(bool disposing) { if (disposing) _closed = true; base.Dispose(disposing); }
        public override int FieldCount => 2;
        public override int Depth => 0;
        public override bool HasRows => rows.Length > 0;
        public override int RecordsAffected => -1;
        public override object this[int ordinal] => throw new NotSupportedException();
        public override object this[string name] => throw new NotSupportedException();
        public override bool Read() => throw new NotSupportedException();
        public override bool NextResult() => throw new NotSupportedException();
        public override string GetName(int ordinal) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => throw new NotSupportedException();
        public override object GetValue(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => throw new NotSupportedException();
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override string GetString(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override bool IsDBNull(int ordinal) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
    }
}
