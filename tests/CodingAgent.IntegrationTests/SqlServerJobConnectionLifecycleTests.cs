using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using CodingAgent.Api.Jobs;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerJobConnectionLifecycleTests
{
    public static TheoryData<bool, string, string> Failures
    {
        get
        {
            var cases = new TheoryData<bool, string, string>();
            foreach (var asynchronous in new[] { false, true })
                foreach (var primary in new[] { "failure", "cancellation", "timeout" })
                    foreach (var cleanup in new[] { "success", "sync-failure", "async-failure" })
                        cases.Add(asynchronous, primary, cleanup);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task FailedOpenPreservesPrimaryInstanceStackAndTokenAfterExactlyOneCleanup(bool asynchronous, string primaryKind, string cleanup)
    {
        using var cancellation = new CancellationTokenSource();
        if (primaryKind == "cancellation") cancellation.Cancel();
        Exception primary = primaryKind switch
        {
            "cancellation" => new OperationCanceledException("original cancellation", cancellation.Token),
            "timeout" => new TimeoutException("original timeout"),
            _ => new InvalidOperationException("original open failure")
        };
        var secondary = new IOException("secondary cleanup failure");
        var connection = new ControlledConnection(primary, asynchronous, cleanup, secondary);
        var observed = await Record.ExceptionAsync(() => SqlAgentJobConnectionLifecycle.OpenAsync(connection, cancellation.Token));
        Assert.Same(primary, observed);
        Assert.Contains(nameof(ControlledConnection.ThrowPrimary), observed!.StackTrace, StringComparison.Ordinal);
        Assert.Equal(cancellation.Token, connection.OpenToken);
        if (observed is OperationCanceledException canceled) Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.Equal(1, connection.OpenCalls);
        Assert.Equal(1, connection.DisposeCalls);
        Assert.Null(observed.InnerException);
        Assert.Empty(observed.Data);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PendingCleanupRetainsOperationAndPermitEvenAfterCallerCancellation(bool canceledOpen, bool cleanupFails)
    {
        using var cancellation = new CancellationTokenSource();
        Exception primary = canceledOpen
            ? new OperationCanceledException("original cancellation", cancellation.Token)
            : new InvalidOperationException("original failure");
        var connection = new ControlledConnection(primary, true, "pending", new IOException("cleanup")) { FailPendingCleanup = cleanupFails };
        var gate = new SqlAgentJobReadAdmissionGate(1);
        var operation = OpenWithPermitAsync(connection, gate, cancellation.Token);
        await connection.CleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            cancellation.Cancel();
            Assert.False(operation.IsCompleted);
            Assert.Equal(1, gate.ActiveCount);
            var capacity = Assert.Throws<InvalidOperationException>(() => gate.Acquire(CancellationToken.None));
            Assert.Equal(SqlAgentJobReadAdmissionGate.CapacityError, capacity.Message);
            Assert.Equal(1, connection.DisposeCalls);
        }
        finally
        {
            connection.AllowCleanup.TrySetResult();
        }
        Assert.Same(primary, await Record.ExceptionAsync(() => operation));
        Assert.Equal(0, gate.ActiveCount);
        using (gate.Acquire(CancellationToken.None)) Assert.Equal(1, gate.ActiveCount);
        Assert.Equal(0, gate.ActiveCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulOpenRemainsCallerOwned(bool asynchronous)
    {
        var connection = new ControlledConnection(null, asynchronous, "success", new IOException("unused"));
        using var cancellation = new CancellationTokenSource();
        await SqlAgentJobConnectionLifecycle.OpenAsync(connection, cancellation.Token);
        Assert.Equal(1, connection.OpenCalls);
        Assert.Equal(0, connection.DisposeCalls);
        Assert.Equal(cancellation.Token, connection.OpenToken);
        await connection.DisposeAsync();
        Assert.Equal(1, connection.DisposeCalls);
    }

    [Theory]
    [InlineData("sync-failure")]
    [InlineData("async-failure")]
    public async Task CallerDisposalAfterSuccessIsNotSwallowed(string cleanup)
    {
        var secondary = new IOException("caller-owned disposal");
        var connection = new ControlledConnection(null, true, cleanup, secondary);
        await SqlAgentJobConnectionLifecycle.OpenAsync(connection, CancellationToken.None);
        Assert.Equal(0, connection.DisposeCalls);
        Assert.Same(secondary, await Record.ExceptionAsync(async () => await connection.DisposeAsync()));
        Assert.Equal(1, connection.DisposeCalls);
    }

    [Theory]
    [InlineData("sync-failure")]
    [InlineData("async-failure")]
    public async Task CleanupCancellationCannotReclassifyANoncanceledOpenFailure(string cleanup)
    {
        var primary = new InvalidOperationException("open");
        var connection = new ControlledConnection(primary, true, cleanup, new OperationCanceledException("cleanup"));
        var operation = SqlAgentJobConnectionLifecycle.OpenAsync(connection, CancellationToken.None);
        Assert.Same(primary, await Record.ExceptionAsync(() => operation));
        Assert.True(operation.IsFaulted);
        Assert.False(operation.IsCanceled);
        Assert.Equal(1, connection.DisposeCalls);
    }

    [Fact]
    public async Task ConcurrentIndependentFailuresNeverExchangeExceptionsOrResources()
    {
        var connections = Enumerable.Range(0, 32).Select(i => new ControlledConnection(
            new InvalidOperationException("original " + i), true, "async-failure", new IOException("secondary " + i))).ToArray();
        var outcomes = await Task.WhenAll(connections.Select(c => Record.ExceptionAsync(() => SqlAgentJobConnectionLifecycle.OpenAsync(c, CancellationToken.None))));
        for (var i = 0; i < connections.Length; i++)
        {
            Assert.Same(connections[i].Primary, outcomes[i]);
            Assert.Equal(1, connections[i].OpenCalls);
            Assert.Equal(1, connections[i].DisposeCalls);
        }
    }

    [Fact]
    public async Task NullConnectionIsRejectedBeforeProviderUse()
    {
        var error = await Assert.ThrowsAsync<ArgumentNullException>(() => SqlAgentJobConnectionLifecycle.OpenAsync(null!, CancellationToken.None));
        Assert.Equal("connection", error.ParamName);
    }

    [Fact]
    public void SourceWiring_ActualStoreDelegatesOpenCleanupWithoutChangingItsAdmissionScopes()
    {
        // Supplementary source linkage; controlled DbConnection tests are not live SqlClient evidence.
        var root = Directory.GetParent(Path.GetDirectoryName(SqlServerAgentJobStoreDatabase.FindSchemaScript())!)!.FullName;
        var source = File.ReadAllText(Path.Combine(root, "src", "CodingAgent.Api", "Jobs", "SqlServerAgentJobStore.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("var connection = new SqlConnection(_connectionString);\n        await SqlAgentJobConnectionLifecycle.OpenAsync(connection, cancellationToken);\n        return connection;", source, StringComparison.Ordinal);
    }

    private static async Task OpenWithPermitAsync(DbConnection connection, SqlAgentJobReadAdmissionGate gate, CancellationToken cancellationToken)
    {
        using var lease = gate.Acquire(cancellationToken);
        await SqlAgentJobConnectionLifecycle.OpenAsync(connection, cancellationToken);
    }

    private sealed class ControlledConnection(Exception? primary, bool asynchronous, string cleanup, Exception secondary) : DbConnection
    {
        public Exception? Primary => primary;
        public int OpenCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public CancellationToken OpenToken { get; private set; }
        public bool FailPendingCleanup { get; init; }
        public TaskCompletionSource CleanupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "controlled-no-sql";
        public override string DataSource => "controlled-no-network";
        public override string ServerVersion => "test";
        public override ConnectionState State => ConnectionState.Closed;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() => throw new NotSupportedException();
        public override void Open() => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            OpenCalls++;
            OpenToken = cancellationToken;
            if (asynchronous) return OpenLaterAsync();
            ThrowPrimary();
            return Task.CompletedTask;
        }
        private async Task OpenLaterAsync()
        {
            await Task.Yield();
            ThrowPrimary();
        }
        public void ThrowPrimary()
        {
            if (primary is not null) throw primary;
        }
        public override ValueTask DisposeAsync()
        {
            DisposeCalls++;
            CleanupStarted.TrySetResult();
            return cleanup switch
            {
                "sync-failure" => throw secondary,
                "async-failure" => new ValueTask(FailCleanupLaterAsync()),
                "pending" => new ValueTask(PendingCleanupAsync()),
                _ => ValueTask.CompletedTask
            };
        }
        private async Task FailCleanupLaterAsync()
        {
            await Task.Yield();
            throw secondary;
        }
        private async Task PendingCleanupAsync()
        {
            await AllowCleanup.Task;
            if (FailPendingCleanup) throw secondary;
        }
    }
}
