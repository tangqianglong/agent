using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerSequentialPayloadCommandTests
{
    private static readonly Func<DbDataReader, int, int, Guid, AgentResourceOwner> ReadOwner =
        typeof(SqlServerAgentJobStore).GetMethod("ReadOwner", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<DbDataReader, int, int, Guid, AgentResourceOwner>>();
    private static readonly Func<DbDataReader, int, int, AgentJobIdempotency?> ReadIdempotency =
        typeof(SqlServerAgentJobStore).GetMethod("ReadIdempotency", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<DbDataReader, int, int, AgentJobIdempotency?>>();
    private static readonly Func<DbDataReader, int, int, AgentJobDecisionIdempotency?> ReadDecision =
        typeof(SqlServerAgentJobStore).GetMethod("ReadDecisionIdempotency", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<DbDataReader, int, int, AgentJobDecisionIdempotency?>>();

    [Fact]
    public async Task PayloadExecution_ExactSequentialFlagsAndTokenWithoutTakingOwnership()
    {
        using var cancellation = new CancellationTokenSource();
        using var table = SqlServerSequentialPayloadReadTests.ClaimTable();
        using var reader = new StrictSequentialPayloadReader(table.CreateDataReader());
        using var command = new RecordingCommand(reader);
        var returned = await SqlServerAgentJobStore.ExecutePayloadReaderAsync(command, cancellation.Token);
        Assert.Same(reader, returned);
        Assert.Equal(CommandBehavior.SequentialAccess, command.Behavior);
        Assert.Equal(cancellation.Token, command.Token);
        Assert.Equal(1, command.Calls);
        Assert.False(command.WasDisposed);
        Assert.False(reader.IsClosed);
        var response = await SqlServerAgentJobStore.ReadAgentJobLeaseClaimResponseAsync(returned, cancellation.Token);
        Assert.Equal(SqlServerSequentialPayloadReadTests.Payload, response!.Payload);
        Assert.Equal(1, reader.TextDisposeCount);
        Assert.False(reader.IsClosed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PayloadExecution_ProviderFailuresPropagateWithNoDefaultRetry(bool cancellation)
    {
        using var source = new CancellationTokenSource();
        using var table = SqlServerSequentialPayloadReadTests.ClaimTable();
        using var reader = new StrictSequentialPayloadReader(table.CreateDataReader());
        Exception expected = cancellation ? new OperationCanceledException(source.Token) : new IOException("synthetic command failure");
        using var command = new RecordingCommand(reader) { Failure = expected };
        var error = await Record.ExceptionAsync(() => SqlServerAgentJobStore.ExecutePayloadReaderAsync(command, source.Token));
        Assert.Same(expected, error);
        Assert.Equal(CommandBehavior.SequentialAccess, command.Behavior);
        Assert.Equal(source.Token, command.Token);
        Assert.Equal(1, command.Calls);
        Assert.False(command.WasDisposed);
        Assert.False(reader.IsClosed);
    }

    [Fact]
    public async Task PayloadExecution_PreCancelledTokenReachesProviderUnchanged()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        using var table = SqlServerSequentialPayloadReadTests.ClaimTable();
        using var reader = new StrictSequentialPayloadReader(table.CreateDataReader());
        using var command = new RecordingCommand(reader);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SqlServerAgentJobStore.ExecutePayloadReaderAsync(command, source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal(source.Token, command.Token);
        Assert.Equal(CommandBehavior.SequentialAccess, command.Behavior);
        Assert.Equal(1, command.Calls);
        Assert.Equal(0, reader.CharactersRead);
        Assert.False(command.WasDisposed);
    }

    [Fact]
    public void PayloadExecution_NullCommandFailsBeforeDispatch() =>
        Assert.Throws<ArgumentNullException>(() => { _ = SqlServerAgentJobStore.ExecutePayloadReaderAsync(null!, CancellationToken.None); });

    [Theory]
    [InlineData("valid")]
    [InlineData("both-null")]
    [InlineData("left-null")]
    [InlineData("right-null")]
    [InlineData("left-upper")]
    [InlineData("right-upper")]
    [InlineData("short")]
    public void Owner_ConsumesEachColumnBeforeAdvancingAndKeepsCanonicalAdmission(string shape)
    {
        var (left, right) = Pair(shape);
        using var table = PairTable(left, right);
        using var reader = new StrictSequentialPayloadReader(table.CreateDataReader());
        Assert.True(reader.Read());
        if (shape == "valid")
        {
            Assert.Equal(new AgentResourceOwner(left!, right!),
                ReadOwner(reader, 1, 2, SqlServerSequentialPayloadReadTests.JobId));
        }
        else
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                ReadOwner(reader, 1, 2, SqlServerSequentialPayloadReadTests.JobId));
            Assert.Equal($"SQL agent job {SqlServerSequentialPayloadReadTests.JobId} has {(shape.Contains("null", StringComparison.Ordinal) ? "no resource owner" : "a non-canonical resource owner")}.", error.Message);
        }
        Assert.Equal("tail", reader.GetString(3));
        Assert.False(reader.IsClosed);
    }

    [Theory]
    [InlineData(false, "valid")]
    [InlineData(true, "valid")]
    [InlineData(false, "both-null")]
    [InlineData(true, "both-null")]
    [InlineData(false, "left-null")]
    [InlineData(true, "left-null")]
    [InlineData(false, "right-null")]
    [InlineData(true, "right-null")]
    [InlineData(false, "left-upper")]
    [InlineData(true, "left-upper")]
    [InlineData(false, "right-upper")]
    [InlineData(true, "right-upper")]
    [InlineData(false, "short")]
    [InlineData(true, "short")]
    public void Idempotency_ForwardOnlyReadsPreserveCompletePairAdmission(bool decision, string shape)
    {
        var (left, right) = Pair(shape);
        using var table = PairTable(left, right);
        using var reader = new StrictSequentialPayloadReader(table.CreateDataReader());
        Assert.True(reader.Read());
        object? Read() => decision ? ReadDecision(reader, 1, 2) : ReadIdempotency(reader, 1, 2);
        if (shape == "valid")
        {
            object expected = decision ? new AgentJobDecisionIdempotency(left!, right!) : new AgentJobIdempotency(left!, right!);
            Assert.Equal(expected, Read());
        }
        else if (shape == "both-null") Assert.Null(Read());
        else
        {
            var error = Assert.Throws<InvalidOperationException>(Read);
            var kind = decision ? "decision idempotency" : "idempotency";
            Assert.Equal(shape.Contains("null", StringComparison.Ordinal)
                ? $"SQL agent job contains incomplete {kind} metadata."
                : $"SQL agent job {kind} metadata must contain lowercase SHA-256 hex digests.", error.Message);
            Assert.Null(error.InnerException);
        }
        Assert.Equal("tail", reader.GetString(3));
        Assert.False(reader.IsClosed);
    }

    [Theory]
    [InlineData("private async Task<IReadOnlyList<AgentJobSnapshot>> LoadSnapshotsAsync(", 2)]
    [InlineData("public async Task<AgentJobSnapshot?> LoadJobAsync(", 1)]
    [InlineData("public async Task<AgentJobLease?> TryClaimNextAsync(", 1)]
    [InlineData("private async Task<AgentJobLease?> TryBeginDecisionOnceAsync(", 1)]
    [InlineData("private async Task<AgentJobLease?> TryClaimDecisionCoreAsync(", 1)]
    [InlineData("private async Task<IReadOnlyList<AgentJobEvent>> LoadEventsAfterAsync(", 1)]
    [InlineData("private async Task<IReadOnlyList<AgentJobEvent>> LoadRecentEventsAsync(", 1)]
    public void SourceWiring_AllEightPayloadSitesUseTheTestedExecutionHelper(string signature, int count)
    {
        var schema = SqlServerAgentJobStoreDatabase.FindSchemaScript();
        var root = Directory.GetParent(Path.GetDirectoryName(schema)!)!.FullName;
        var source = File.ReadAllText(Path.Combine(root, "src", "CodingAgent.Api", "Jobs", "SqlServerAgentJobStore.cs"));
        var start = source.IndexOf("    " + signature, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var next = Regex.Match(source[(start + 4 + signature.Length)..], @"\n    (?:public|private|internal) ");
        Assert.True(next.Success);
        var method = source.Substring(start, 4 + signature.Length + next.Index);
        Assert.Equal(count, Regex.Matches(method, Regex.Escape("ExecutePayloadReaderAsync(command, cancellationToken)")).Count);
        Assert.DoesNotContain("command.ExecuteReaderAsync", method, StringComparison.Ordinal);
        Assert.Equal(8, Regex.Matches(source, Regex.Escape("ExecutePayloadReaderAsync(command, cancellationToken)")).Count);
    }

    private static (string? Left, string? Right) Pair(string shape) => shape switch
    {
        "both-null" => (null, null),
        "left-null" => (null, new string('b', 64)),
        "right-null" => (new string('a', 64), null),
        "left-upper" => (new string('A', 64), new string('b', 64)),
        "right-upper" => (new string('a', 64), new string('B', 64)),
        "short" => ("a", new string('b', 64)),
        _ => (new string('a', 64), new string('b', 64))
    };

    private static DataTable PairTable(string? left, string? right)
    {
        var table = new DataTable();
        foreach (var name in new[] { "prefix", "left", "right", "tail" }) table.Columns.Add(name, typeof(string));
        table.Rows.Add("prefix", left is null ? DBNull.Value : left, right is null ? DBNull.Value : right, "tail");
        return table;
    }

    private sealed class RecordingCommand(DbDataReader reader) : DbCommand
    {
        public int Calls { get; private set; }
        public CommandBehavior Behavior { get; private set; }
        public CancellationToken Token { get; private set; }
        public bool WasDisposed { get; private set; }
        public Exception? Failure { get; init; }
        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            Calls++;
            Behavior = behavior;
            Token = cancellationToken;
            if (Failure is { } error) return Task.FromException<DbDataReader>(error);
            return cancellationToken.IsCancellationRequested ? Task.FromCanceled<DbDataReader>(cancellationToken) : Task.FromResult(reader);
        }
        [AllowNull]
        public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        public override void Cancel() => throw new NotSupportedException();
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object? ExecuteScalar() => throw new NotSupportedException();
        public override void Prepare() => throw new NotSupportedException();
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException("Unexpected synchronous fallback.");
        protected override void Dispose(bool disposing) { if (disposing) WasDisposed = true; base.Dispose(disposing); }
    }
}
