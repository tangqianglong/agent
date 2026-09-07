using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class RetainedGitReferenceHealthAdmissionTests
{
    private static readonly DateTimeOffset DatabaseNow = new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(-1, 0, 1)]
    [InlineData(int.MinValue, 0, 1)]
    [InlineData(0, -1, 1)]
    [InlineData(0, int.MinValue, 1)]
    [InlineData(2, 0, 1)]
    [InlineData(0, 2, 1)]
    [InlineData(102, 0, 101)]
    [InlineData(0, 102, 101)]
    [InlineData(1000002, 0, 1000001)]
    [InlineData(0, 1000002, 1000001)]
    [InlineData(int.MaxValue, 0, 1000001)]
    [InlineData(0, int.MaxValue, 1000001)]
    public async Task CountersMustBeWithinTheRequestedInclusiveBound(int ready, int manual, int limit)
    {
        using var command = Command(ready, manual);
        await Reject(command, limit, "requested bound");
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(100, 101, 101)]
    [InlineData(1000001, 1000001, 1000001)]
    public async Task ZeroAndInclusiveBoundCountersRemainValid(int ready, int manual, int limit)
    {
        using var command = Command(ready, manual);
        var result = await Query(command, limit);
        Assert.Equal(ready, result.ReadyCount); Assert.Equal(manual, result.ManualRecoveryCount);
        AssertReaderDisposed(command);
    }

    [Theory]
    [InlineData(-840)]
    [InlineData(-60)]
    [InlineData(60)]
    [InlineData(840)]
    public async Task DatabaseObservationReceiptMustHaveUtcOffset(int offsetMinutes)
    {
        using var command = Command(observed: DatabaseNow.ToOffset(TimeSpan.FromMinutes(offsetMinutes)));
        await Reject(command, 4, "UTC");
    }

    [Theory]
    [InlineData(-120)]
    [InlineData(0)]
    [InlineData(120)]
    public async Task OldestReadyAfterCapturedDatabaseTimeIsInvalid(int offsetMinutes)
    {
        using var command = Command(oldest: DatabaseNow.AddTicks(1).ToOffset(TimeSpan.FromMinutes(offsetMinutes)));
        await Reject(command, 4, "database cutoff");
    }

    [Theory]
    [InlineData(-840, -1)]
    [InlineData(-840, 0)]
    [InlineData(0, -1)]
    [InlineData(0, 0)]
    [InlineData(840, -1)]
    [InlineData(840, 0)]
    public async Task OldestReadyIsComparedAsAnInstantNotByItsStoredOffset(int offsetMinutes, int ticks)
    {
        var oldest = DatabaseNow.AddTicks(ticks).ToOffset(TimeSpan.FromMinutes(offsetMinutes));
        using var command = Command(oldest: oldest);
        var result = await Query(command, 4);
        Assert.Equal(oldest, result.OldestReadyAt);
        Assert.Equal(oldest.Offset, result.OldestReadyAt!.Value.Offset);
        AssertReaderDisposed(command);
    }

    // Counts and MIN are separate READPAST statements; concurrent changes are allowed.
    [Theory]
    [InlineData(0, true)]
    [InlineData(4, false)]
    public async Task CountAndOldestAreNotRequiredToBeAnAtomicSnapshot(int ready, bool hasOldest)
    {
        using var command = Command(ready, oldest: hasOldest ? DatabaseNow.AddHours(-1) : null);
        var result = await Query(command, 4);
        Assert.Equal(ready, result.ReadyCount); Assert.Equal(hasOldest, result.OldestReadyAt.HasValue);
        AssertReaderDisposed(command);
    }

    [Theory]
    [InlineData("negative-ready")]
    [InlineData("negative-manual")]
    [InlineData("excess-ready")]
    [InlineData("excess-manual")]
    [InlineData("observation-offset")]
    [InlineData("oldest-future")]
    public async Task ActualHealthCheckRejectsUnsupportedReceiptsWithoutPublishingTheirData(string kind)
    {
        using var command = kind switch
        {
            "negative-ready" => Command(-1),
            "negative-manual" => Command(manual: -1),
            "excess-ready" => Command(5),
            "excess-manual" => Command(manual: 5),
            "observation-offset" => Command(observed: DatabaseNow.ToOffset(TimeSpan.FromHours(1))),
            _ => Command(oldest: DatabaseNow.AddTicks(1))
        };
        var store = new QueryStore(command);
        var result = await HealthCheck(store).CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("CommitOnly Git reference retention could not be inspected.", result.Description);
        Assert.IsType<RetainedGitReferenceStoreUnavailableException>(result.Exception);
        Assert.Empty(result.Data);
        Assert.Equal(1, store.Calls); Assert.Equal(4, store.Limit);
        AssertReaderDisposed(command);
    }

    [Theory]
    [InlineData(0, 0, HealthStatus.Healthy)]
    [InlineData(3, 0, HealthStatus.Healthy)]
    [InlineData(4, 0, HealthStatus.Degraded)]
    [InlineData(4, 1, HealthStatus.Unhealthy)]
    [InlineData(0, 1, HealthStatus.Unhealthy)]
    public async Task ActualHealthCheckPreservesThresholdAndManualRecoveryPriority(int ready, int manual, HealthStatus expected)
    {
        using var command = Command(ready, manual);
        var store = new QueryStore(command);
        var result = await HealthCheck(store).CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(expected, result.Status); Assert.Null(result.Exception);
        Assert.Equal(ready, result.Data["readyRecords"]); Assert.Equal(manual, result.Data["manualRecoveryRecords"]);
        Assert.Equal(1, store.Calls); Assert.Equal(4, store.Limit);
        AssertReaderDisposed(command);
    }

    [Theory]
    [InlineData(-24)]
    [InlineData(24)]
    public async Task ActualHealthCheckDoesNotUseCallerClockForDatabaseReceiptAdmission(int callerHours)
    {
        using var command = Command(1, oldest: DatabaseNow);
        var store = new QueryStore(command); var callerNow = DatabaseNow.AddHours(callerHours);
        var result = await HealthCheck(store, callerNow).CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, result.Status); Assert.Null(result.Exception);
        Assert.Equal(callerNow, store.CallerNow); AssertReaderDisposed(command);
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1000002)]
    [InlineData(int.MaxValue)]
    public async Task InvalidPublicBoundFailsBeforeConnectionStringParsing(int limit)
    {
        // Deliberately invalid syntax: no network, TLS settings or live SQL endpoint.
        var store = new SqlServerRetainedGitReferenceStore("not-a-connection-string", new AgentCommitRetentionOptions());
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.GetHealthAsync(DatabaseNow, limit, CancellationToken.None));
        Assert.Equal("readyCountLimit", error.ParamName);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(101)]
    [InlineData(1000001)]
    public async Task ValidPublicBoundReachesConnectionConfigurationValidation(int limit)
    {
        var store = new SqlServerRetainedGitReferenceStore("not-a-connection-string", new AgentCommitRetentionOptions());
        // Exact ArgumentException, not its ArgumentOutOfRangeException subtype: bound admitted.
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetHealthAsync(DatabaseNow, limit, CancellationToken.None));
    }

    private static CommitRetentionHealthCheck HealthCheck(QueryStore store, DateTimeOffset? now = null) =>
        new(store, new AgentCommitRetentionOptions { Enabled = true, HealthMaxReadyRecords = 3 }, new FixedTimeProvider(now ?? DatabaseNow));
    private static ReceiptCommand Command(int ready = 0, int manual = 0, DateTimeOffset? oldest = null, DateTimeOffset? observed = null)
    {
        var table = new DataTable();
        table.Columns.Add("ReadyCount", typeof(int)); table.Columns.Add("ManualRecoveryCount", typeof(int));
        table.Columns.Add("OldestReadyAt", typeof(DateTimeOffset)); table.Columns.Add("ObservedAt", typeof(DateTimeOffset));
        table.Rows.Add(ready, manual, oldest is null ? DBNull.Value : oldest.Value, observed ?? DatabaseNow);
        return new ReceiptCommand(table);
    }
    private static Task<RetainedGitReferenceHealthSnapshot> Query(DbCommand command, int limit, CancellationToken token = default)
    {
        var method = typeof(SqlServerRetainedGitReferenceStore).GetMethod("ExecuteHealthQueryAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task<RetainedGitReferenceHealthSnapshot>>(method.Invoke(null, [command, limit, token]));
    }
    private static async Task Reject(ReceiptCommand command, int limit, string reason)
    {
        var error = await Assert.ThrowsAsync<RetainedGitReferenceStoreUnavailableException>(() => Query(command, limit));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal); AssertReaderDisposed(command);
    }
    private static void AssertReaderDisposed(ReceiptCommand command)
    {
        Assert.Equal(1, command.Calls); Assert.Equal(CommandBehavior.SequentialAccess, command.Behavior);
        Assert.NotNull(command.Reader); Assert.True(command.Reader.IsClosed);
    }
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private sealed class QueryStore(ReceiptCommand command) : IRetainedGitReferenceStore
    {
        public int Calls { get; private set; }
        public int Limit { get; private set; }
        public DateTimeOffset CallerNow { get; private set; }
        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(DateTimeOffset now, int readyCountLimit, CancellationToken cancellationToken)
        {
            Calls++; Limit = readyCountLimit; CallerNow = now;
            return Query(command, readyCountLimit, cancellationToken);
        }
        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(RetainedGitReferenceDefinition definition, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(RetainedGitReferenceCursor? after, DateTimeOffset now, int pageSize, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(Guid retentionId, long expectedRevision, DateTimeOffset now, DateTimeOffset dispatchRecoveryAt, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryScheduleRetryAsync(Guid retentionId, long expectedRevision, DateTimeOffset now, DateTimeOffset nextAttemptAt, string failureCode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryCompleteAsync(Guid retentionId, long expectedRevision, DateTimeOffset now, string completionCode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryMarkManualRecoveryAsync(Guid retentionId, long expectedRevision, DateTimeOffset now, string failureCode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
    private sealed class ReceiptCommand(DataTable table) : DbCommand
    {
        public int Calls { get; private set; }
        public CommandBehavior? Behavior { get; private set; }
        public DbDataReader? Reader { get; private set; }
        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            Calls++; Behavior = behavior; cancellationToken.ThrowIfCancellationRequested();
            Reader = table.CreateDataReader(); return Task.FromResult(Reader);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) table.Dispose(); base.Dispose(disposing);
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
}
