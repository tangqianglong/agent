using System.Net;
using System.Net.Sockets;
using System.Reflection;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed class CommandApprovalExpiryRecoveryTests
{
    private static readonly TimeSpan ObservationLimit = TimeSpan.FromSeconds(6);
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(61)]
    [InlineData(int.MaxValue)]
    public void ConstructorRejectsUnboundedOrInvalidBudget(int seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Store(seconds: seconds));

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(60)]
    public void ConstructorAcceptsExistingStartupBounds(int seconds) => Assert.NotNull(Store(seconds: seconds));

    [Theory]
    [InlineData(1205)]
    [InlineData(-2)]
    [InlineData(51221)]
    public void ManagedSqlErrorFixtureRetainsExactNumber(int number)
    {
        var error = SqlFailure(number);
        Assert.Equal(number, error.Number); Assert.Equal(number, Assert.Single(error.Errors.Cast<SqlError>()).Number);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("expire")]
    public async Task PreCanceledCallPreservesOriginalToken(string kind)
    {
        using var caller = new CancellationTokenSource(); caller.Cancel();
        var error = await Record.ExceptionAsync(() => Invoke(Store(), kind, caller.Token));
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task InvalidPageStillFailsBeforeCancellation(int page)
    {
        using var caller = new CancellationTokenSource(); caller.Cancel();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Store().ListExpiredAsync(null, page, caller.Token));
    }

    [Fact]
    public async Task InvalidCandidateStillFailsBeforeCancellation()
    {
        using var caller = new CancellationTokenSource(); caller.Cancel(); var store = Store();
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.ExpireAndRequeueAsync(null!, caller.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ExpireAndRequeueAsync(Candidate() with { Status = DurableCommandApprovalStatus.Granted }, caller.Token));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("expire")]
    public async Task RealSqlPreloginStallHonorsWholeCallBudget(string kind)
    {
        using var peer = new PreloginBlackhole(); using var caller = new CancellationTokenSource();
        var pending = Invoke(Store(peer.ConnectionString), kind, caller.Token);
        try
        {
            await peer.AcceptPreloginAsync();
            var error = await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
            Assert.Contains("deadline", Assert.IsType<CommandApprovalExpiryUnavailableException>(error).Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(caller.IsCancellationRequested); Assert.False(peer.HasQueuedConnection);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    [Theory]
    [InlineData("list")]
    [InlineData("expire")]
    public async Task RealSqlCallerCancellationRetainsOriginalAuthority(string kind)
    {
        using var peer = new PreloginBlackhole(); using var caller = new CancellationTokenSource();
        var pending = Invoke(Store(peer.ConnectionString, 15), kind, caller.Token);
        try
        {
            await peer.AcceptPreloginAsync(); await caller.CancelAsync();
            var error = await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
            Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            Assert.False(peer.HasQueuedConnection);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    [Fact]
    public async Task ConstructorSnapshotsBudgetBeforeOptionsMutation()
    {
        using var peer = new PreloginBlackhole(); using var caller = new CancellationTokenSource();
        var options = new AgentCommandApprovalExpiryOptions { CommandTimeoutSeconds = 1 };
        var store = new SqlServerCommandApprovalExpiryStore(peer.ConnectionString, options); options.CommandTimeoutSeconds = 60;
        var pending = store.ListExpiredAsync(null, 1, caller.Token);
        try
        {
            await peer.AcceptPreloginAsync();
            var error = await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
            Assert.Contains("deadline", Assert.IsType<CommandApprovalExpiryUnavailableException>(error).Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    [Fact]
    public async Task WrappedDeadlockRetriesSameOwnedWorkAndPreservesCandidateIdentity()
    {
        var candidate = Candidate(); var seen = new List<CommandApprovalExpiryCandidate>(); var tokens = new List<CancellationToken>();
        var failure = Wrapped(1205); var calls = 0;
        var actual = await Budget(15, token =>
        {
            seen.Add(candidate); tokens.Add(token);
            return ++calls == 1 ? Task.FromException<CommandApprovalExpiryCandidate>(failure) : Task.FromResult(candidate);
        });
        Assert.Same(candidate, actual); Assert.Equal(2, calls); Assert.All(seen, item => Assert.Same(candidate, item));
        Assert.True(tokens[0].CanBeCanceled); Assert.Equal(tokens[0], tokens[1]);
    }

    [Fact]
    public async Task WrappedDeadlockExhaustionRetainsFinalDomainFailureAndFourAttemptLimit()
    {
        var calls = 0; CommandApprovalExpiryUnavailableException? last = null;
        var error = await Assert.ThrowsAsync<CommandApprovalExpiryUnavailableException>(() => Budget<int>(15, _ =>
        {
            calls++; last = Wrapped(1205); return Task.FromException<int>(last);
        }));
        Assert.Equal(SqlServerDeadlockRetryPolicy.DefaultMaximumAttempts, calls); Assert.Same(last, error);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(53)]
    [InlineData(64)]
    [InlineData(233)]
    [InlineData(4060)]
    [InlineData(51220)]
    [InlineData(51221)]
    [InlineData(51222)]
    [InlineData(51223)]
    [InlineData(51224)]
    [InlineData(51225)]
    [InlineData(51226)]
    [InlineData(51227)]
    public async Task NonDeadlockSqlFailureNeverRetries(int number)
    {
        var failure = Wrapped(number); var calls = 0;
        var actual = await Assert.ThrowsAsync<CommandApprovalExpiryUnavailableException>(() => Budget<int>(15, _ =>
        { calls++; return Task.FromException<int>(failure); }));
        Assert.Same(failure, actual); Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("message")]
    [InlineData("nested")]
    [InlineData("integrity")]
    [InlineData("conflict")]
    [InlineData("raw-sql")]
    public async Task OnlyImmediateExpiryUnavailableSqlDeadlockShapeRetries(string shape)
    {
        Exception failure = shape switch
        {
            "message" => new CommandApprovalExpiryUnavailableException("1205 deadlock-looking untrusted message"),
            "nested" => new CommandApprovalExpiryUnavailableException("outer", new InvalidOperationException("middle", SqlFailure(1205))),
            "integrity" => new CommandApprovalExpiryIntegrityException(51224, "integrity", SqlFailure(1205)),
            "conflict" => new CommandApprovalExpiryConflictException(51221, "conflict", SqlFailure(1205)),
            _ => SqlFailure(1205)
        };
        var calls = 0;
        var actual = await Record.ExceptionAsync(() => Budget<int>(15, _ => { calls++; return Task.FromException<int>(failure); }));
        Assert.Same(failure, actual); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task BudgetIsNotRestartedBetweenDeadlockAttempts()
    {
        var calls = 0; var tokens = new List<CancellationToken>();
        var error = await Assert.ThrowsAsync<CommandApprovalExpiryUnavailableException>(() => Budget<int>(1, async token =>
        {
            tokens.Add(token); calls++;
            if (calls == 1) { await Task.Delay(TimeSpan.FromMilliseconds(600), token); throw Wrapped(1205); }
            await Task.Delay(Timeout.InfiniteTimeSpan, token); return 1;
        }).WaitAsync(ObservationLimit));
        Assert.Contains("deadline", error.Message, StringComparison.OrdinalIgnoreCase); Assert.Equal(2, calls);
        Assert.Equal(tokens[0], tokens[1]); Assert.True(tokens[1].IsCancellationRequested);
    }

    [Fact]
    public async Task CancellationAfterDeadlockPreventsAnotherAttempt()
    {
        using var caller = new CancellationTokenSource(); var calls = 0;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Budget<int>(15, _ =>
        { calls++; caller.Cancel(); return Task.FromException<int>(Wrapped(1205)); }, caller.Token));
        Assert.Equal(1, calls); Assert.Equal(caller.Token, error.CancellationToken);
    }

    [Fact]
    public async Task ExpiredBudgetDoesNotDetachCleanupOrAcceptLateReceipt()
    {
        var canceled = NewSignal(); var release = NewSignal(); var calls = 0; var committed = false; var cleaned = false;
        var pending = Budget(1, async token =>
        {
            calls++; committed = true;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { canceled.TrySetResult(); await release.Task; }
            finally { cleaned = true; }
            return Candidate();
        });
        try
        {
            await canceled.Task.WaitAsync(ObservationLimit); Assert.True(committed); Assert.False(cleaned); Assert.False(pending.IsCompleted);
        }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAsync<CommandApprovalExpiryUnavailableException>(() => pending);
        Assert.Contains("reconciled", error.Message, StringComparison.Ordinal); Assert.True(cleaned); Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationWinsOverLateValueOrCleanupFailure(bool failCleanup)
    {
        using var caller = new CancellationTokenSource(); var calls = 0;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Budget<int>(15, _ =>
        {
            calls++; caller.Cancel();
            return failCleanup ? Task.FromException<int>(new InvalidOperationException("cleanup")) : Task.FromResult(7);
        }, caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CallerCancellationWinsWhenBothTokensAreCanceled()
    {
        using var caller = new CancellationTokenSource();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Budget<int>(1, async token =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { caller.Cancel(); }
            return 7;
        }, caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
    }

    [Fact]
    public async Task UncanceledForeignCancellationIsNotRetriedOrReclassified()
    {
        using var foreign = new CancellationTokenSource(); foreign.Cancel();
        var failure = new OperationCanceledException(foreign.Token); var calls = 0;
        var actual = await Record.ExceptionAsync(() => Budget<int>(15, _ => { calls++; return Task.FromException<int>(failure); }));
        Assert.Same(failure, actual); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SuccessfulReceiptReturnsUnchangedExactlyOnce()
    {
        var receipt = Candidate(); var calls = 0;
        Assert.Same(receipt, await Budget(15, _ => { calls++; return Task.FromResult(receipt); })); Assert.Equal(1, calls);
    }

    private static Task<T> Budget<T>(int seconds, Func<CancellationToken, Task<T>> core, CancellationToken caller = default)
    {
        var method = typeof(SqlServerCommandApprovalExpiryStore).GetMethod("ExecuteWithDeadlineAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (Task<T>)method.MakeGenericMethod(typeof(T)).Invoke(null, [seconds, core, caller])!;
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static SqlServerCommandApprovalExpiryStore Store(string? connection = null, int seconds = 1) => new(connection ??
        "Server=127.0.0.1,1;Database=expiry_recovery;Integrated Security=true;Encrypt=true;Connect Timeout=12;Pooling=false;ConnectRetryCount=0",
        new AgentCommandApprovalExpiryOptions { CommandTimeoutSeconds = seconds });
    private static Task Invoke(SqlServerCommandApprovalExpiryStore store, string kind, CancellationToken token) => kind == "list"
        ? store.ListExpiredAsync(null, 1, token) : store.ExpireAndRequeueAsync(Candidate(), token);
    private static CommandApprovalExpiryCandidate Candidate() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), DurableCommandApprovalStatus.Pending, Now.AddMinutes(-1), Now.AddMinutes(-2));
    private static CommandApprovalExpiryUnavailableException Wrapped(int number) => new("expiry unavailable fixture", SqlFailure(number));
    // Managed error fixtures use the pinned SqlClient constructors, not a SQL server or native TLS handle.
    private static SqlException SqlFailure(int number)
    {
        var errorConstructor = typeof(SqlError).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(Exception)], null);
        Assert.NotNull(errorConstructor);
        var error = (SqlError)errorConstructor.Invoke([number, (byte)1, (byte)13, "fixture", "fixture SQL error", "fixture", 1, null]);
        var collection = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(collection, [error]);
        var constructor = typeof(SqlException).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(string), typeof(SqlErrorCollection), typeof(Exception), typeof(Guid)], null);
        Assert.NotNull(constructor); return (SqlException)constructor.Invoke(["fixture SQL exception", collection, null, Guid.Empty]);
    }
    private static async Task SettleAsync(Task pending, PreloginBlackhole peer, CancellationTokenSource caller)
    {
        peer.ClosePeers(); await caller.CancelAsync();
        _ = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(pending.IsCompleted, "Owned SQL work must settle before fixture disposal.");
    }
    private sealed class PreloginBlackhole : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0); private readonly List<TcpClient> _peers = [];
        public string ConnectionString { get; }
        public bool HasQueuedConnection => _listener.Pending();
        public PreloginBlackhole()
        {
            _listener.Start();
            ConnectionString = new SqlConnectionStringBuilder
            {
                DataSource = $"tcp:127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}",
                InitialCatalog = "isolated_expiry_recovery",
                UserID = "isolated_test_user",
                Password = "not-a-real-sql-credential",
                Encrypt = true,
                TrustServerCertificate = false,
                Pooling = false,
                ConnectRetryCount = 0,
                ConnectTimeout = 12
            }.ConnectionString;
        }
        public async Task AcceptPreloginAsync()
        {
            using var guard = new CancellationTokenSource(ObservationLimit); var peer = await _listener.AcceptTcpClientAsync(guard.Token); _peers.Add(peer);
            var header = new byte[8]; await peer.GetStream().ReadExactlyAsync(header, guard.Token); Assert.Equal(0x12, header[0]);
        }
        public void ClosePeers() { foreach (var peer in _peers) peer.Dispose(); _peers.Clear(); }
        public void Dispose() { ClosePeers(); _listener.Stop(); }
    }
}
