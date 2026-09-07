using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using CodingAgent.Application.ActionJournal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorStoreDeadlineTests
{
    private const string Scope = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Actor = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string CredentialId = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string Key = "operator-store-deadline-test-key-material-at-least-32-bytes";
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly TimeSpan ObservationLimit = TimeSpan.FromSeconds(6);

    [Theory]
    [InlineData(0, 15)]
    [InlineData(-1, 15)]
    [InlineData(31, 31)]
    [InlineData(1, 0)]
    [InlineData(1, -1)]
    [InlineData(1, 61)]
    [InlineData(5, 4)]
    [InlineData(30, 29)]
    public void Constructor_RejectsInvalidOrUnboundedBudgets(int query, int decision) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateStore(query: query, decision: decision));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(30, 60)]
    public void Constructor_AcceptsStartupBounds(int query, int decision) =>
        Assert.NotNull(CreateStore(query: query, decision: decision));

    [Theory]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("grant")]
    [InlineData("deny")]
    public async Task PreCanceledCaller_PreservesOriginalToken(string operation)
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var error = await Record.ExceptionAsync(() => Invoke(CreateStore(), operation, caller.Token));
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("grant")]
    public async Task InvalidInput_RemainsInvalidBeforeCancellation(string operation)
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var store = CreateStore();
        Task pending = operation switch
        {
            "list" => store.ListPendingAsync("invalid", null, 1, caller.Token),
            "get" => store.GetAsync(Guid.Empty, Scope, caller.Token),
            _ => store.DecideAsync(Decision() with { OperationId = Guid.Empty }, caller.Token)
        };
        Assert.IsType<CommandApprovalOperatorInvalidRequestException>(await Record.ExceptionAsync(() => pending));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("grant")]
    [InlineData("deny")]
    public async Task WholeCallBudget_CancelsActualSqlClientPrelogin(string operation)
    {
        using var peer = new PreloginBlackhole();
        using var caller = new CancellationTokenSource();
        var watch = Stopwatch.StartNew();
        var pending = Invoke(CreateStore(peer.ConnectionString), operation, caller.Token);
        try
        {
            await peer.AcceptPreloginAsync();
            Assert.IsType<CommandApprovalOperatorUnavailableException>(
                await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit)));
            Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(500), $"Premature failure: {watch.Elapsed}");
            Assert.True(watch.Elapsed < ObservationLimit, $"Deadline not applied: {watch.Elapsed}");
            Assert.False(caller.IsCancellationRequested);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    [Theory]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("grant")]
    [InlineData("deny")]
    public async Task CallerCancelsActualSqlClientPrelogin_OriginalTokenWins(string operation)
    {
        using var peer = new PreloginBlackhole();
        using var caller = new CancellationTokenSource();
        var pending = Invoke(CreateStore(peer.ConnectionString, 5, 5), operation, caller.Token);
        try
        {
            await peer.AcceptPreloginAsync();
            await caller.CancelAsync();
            var error = await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
            Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    [Fact]
    public async Task Decision_UsesDecisionBudgetRatherThanQueryBudget()
    {
        using var peer = new PreloginBlackhole();
        using var caller = new CancellationTokenSource();
        var watch = Stopwatch.StartNew();
        var pending = Invoke(CreateStore(peer.ConnectionString, 1, 3), "grant", caller.Token);
        try
        {
            await peer.AcceptPreloginAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1300));
            Assert.False(pending.IsCompleted, "The query budget must not replace the decision budget.");
            Assert.IsType<CommandApprovalOperatorUnavailableException>(
                await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit)));
            Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(2));
            Assert.True(watch.Elapsed < ObservationLimit);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Budget_WaitsForActualCleanup_RejectsLateReceiptAndNeverRetries(bool cancelCaller)
    {
        // This is a deterministic boundary simulation, not evidence that a real SQL transaction committed.
        using var caller = new CancellationTokenSource();
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var simulatedCommits = 0;
        var command = Decision();
        CommandApprovalDecisionCommand? observed = null;
        async Task<int> Core(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            observed = command;
            Interlocked.Increment(ref simulatedCommits);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                cleanupEntered.TrySetResult();
                await releaseCleanup.Task;
            }
            if (cancelCaller) throw new IOException("simulated driver cleanup error with sensitive details");
            return 123; // A late receipt may not escape an expired budget.
        }
        var pending = Budget(1, Core, caller.Token);
        try
        {
            await cleanupEntered.Task.WaitAsync(ObservationLimit);
            Assert.False(pending.IsCompleted, "Must not detach outstanding I/O/cleanup on timeout.");
            if (cancelCaller) await caller.CancelAsync();
            releaseCleanup.TrySetResult();
            var error = await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
            if (cancelCaller)
                Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            else
                Assert.IsType<CommandApprovalOperatorUnavailableException>(error);
            Assert.Equal(1, calls);
            Assert.Equal(1, simulatedCommits);
            Assert.Same(command, observed); // No new operation/idempotency identity and no automatic retry.
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await caller.CancelAsync();
            _ = await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
            Assert.True(pending.IsCompleted);
        }
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("missing")]
    [InlineData("conflict")]
    [InlineData("unavailable")]
    [InlineData("unexpected")]
    public async Task Budget_NonCanceledFailuresPreserveExactException(string kind)
    {
        Exception expected = kind switch
        {
            "invalid" => new CommandApprovalOperatorInvalidRequestException("invalid"),
            "missing" => new CommandApprovalOperatorNotFoundException(),
            "conflict" => new CommandApprovalOperatorConflictException("conflict"),
            "unavailable" => new CommandApprovalOperatorUnavailableException("unavailable"),
            _ => new IOException("unrelated failure")
        };
        var calls = 0;
        var pending = Budget<int>(5, _ => { calls++; return Task.FromException<int>(expected); }, CancellationToken.None);
        Assert.Same(expected, await Record.ExceptionAsync(() => pending));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Budget_PreCanceledCallerDoesNotInvokeCore()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var calls = 0;
        var pending = Budget(5, _ => { calls++; return Task.FromResult(123); }, caller.Token);
        var error = await Record.ExceptionAsync(() => pending);
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Budget_OnTimeSuccessReturnsExactReceiptOnce()
    {
        var receipt = new object();
        var calls = 0;
        var actual = await Budget(5, token =>
        {
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);
            calls++;
            return Task.FromResult(receipt);
        }, CancellationToken.None);
        Assert.Same(receipt, actual);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("grant")]
    [InlineData("deny")]
    public async Task Controller_ActualStoreDeadlineIsSanitized503(string operation)
    {
        using var peer = new PreloginBlackhole();
        using var caller = new CancellationTokenSource();
        var options = new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            QueryTimeoutSeconds = 1,
            DecisionTimeoutSeconds = 1,
            Credentials = [new AgentCommandApprovalOperatorCredentialOptions
            {
                ApiKey = Key, CredentialIdSha256 = CredentialId, ActorSha256 = Actor,
                Role = CommandApprovalOperatorRole.Approver, ProjectScopeSha256 = Scope,
                NotBeforeUtc = Now.AddHours(-1), ExpiresAtUtc = Now.AddHours(1)
            }]
        };
        var context = new DefaultHttpContext();
        context.Request.Headers[options.ApiKeyHeaderName] = Key;
        context.Request.Headers["Idempotency-Key"] = "same-operation-key-no-automatic-retry";
        var controller = new CommandApprovalOperatorController(
            new SqlServerCommandApprovalOperatorStore(peer.ConnectionString, options),
            new CommandApprovalOperatorCredentialResolver(options, new Clock()), options)
        { ControllerContext = new ControllerContext { HttpContext = context } };
        var command = Decision();
        var request = new CommandApprovalDecisionRequest(command.JobId, command.RunId, command.RunAttemptId,
            command.NodeExecutionId, command.OperationId, command.ExpectedUpdatedAt, command.ReasonCode);
        async Task<IActionResult?> Execute() => operation switch
        {
            "list" => (await controller.ListPendingAsync(null, 1, caller.Token)).Result,
            "get" => (await controller.GetAsync(command.ApprovalId, caller.Token)).Result,
            "grant" => (await controller.GrantAsync(command.ApprovalId, request, caller.Token)).Result,
            _ => (await controller.DenyAsync(command.ApprovalId, request, caller.Token)).Result
        };
        var pending = Execute();
        try
        {
            await peer.AcceptPreloginAsync();
            var result = Assert.IsAssignableFrom<ObjectResult>(await pending.WaitAsync(ObservationLimit));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
            var problem = Assert.IsType<ProblemDetails>(result.Value);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, problem.Status);
            var text = System.Text.Json.JsonSerializer.Serialize(problem);
            foreach (var secret in new[] { Key, "127.0.0.1", "not-a-real-sql-credential", "SqlException", "PRELOGIN" })
                Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
            Assert.False(caller.IsCancellationRequested);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    private static Task<T> Budget<T>(int seconds, Func<CancellationToken, Task<T>> core, CancellationToken caller)
    {
        var method = typeof(SqlServerCommandApprovalOperatorStore).GetMethod(
            "ExecuteWithDeadlineAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (Task<T>)method.MakeGenericMethod(typeof(T)).Invoke(null, [seconds, core, caller])!;
    }
    private static SqlServerCommandApprovalOperatorStore CreateStore(string? connectionString = null,
        int query = 1, int decision = 1) => new(connectionString ??
        "Server=127.0.0.1,1;Database=operator_deadline;Integrated Security=true;Encrypt=true;Connect Timeout=12;Pooling=false;ConnectRetryCount=0",
        new AgentCommandApprovalOperatorOptions { QueryTimeoutSeconds = query, DecisionTimeoutSeconds = decision });
    private static Task Invoke(SqlServerCommandApprovalOperatorStore store, string operation, CancellationToken caller) => operation switch
    {
        "list" => store.ListPendingAsync(Scope, null, 1, caller),
        "get" => store.GetAsync(Guid.NewGuid(), Scope, caller),
        "grant" => store.DecideAsync(Decision(), caller),
        "deny" => store.DecideAsync(Decision() with { DecisionStatus = DurableCommandApprovalStatus.Denied }, caller),
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
    private static CommandApprovalDecisionCommand Decision() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now, DurableCommandApprovalStatus.Granted, "review.approved",
        AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion, Scope,
        AgentCommandApprovalOperatorOptions.AuthorizationContractVersion, CommandApprovalOperatorRole.Approver,
        Actor, CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(Actor, CommandApprovalOperatorRole.Approver, Scope),
        "existing-operation-idempotency-key", "bounded-test-ticket");
    private static async Task SettleAsync(Task pending, PreloginBlackhole peer, CancellationTokenSource caller)
    {
        peer.ClosePeers();
        await caller.CancelAsync();
        _ = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(pending.IsCompleted, "Owned SQL work must settle before disposing its local fixture.");
    }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class PreloginBlackhole : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _peers = [];
        public string ConnectionString { get; }
        public PreloginBlackhole()
        {
            _listener.Start();
            ConnectionString = new SqlConnectionStringBuilder
            {
                DataSource = $"tcp:127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}",
                InitialCatalog = "isolated_operator_store_deadline",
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
            using var guard = new CancellationTokenSource(ObservationLimit);
            var peer = await _listener.AcceptTcpClientAsync(guard.Token);
            _peers.Add(peer);
            var header = new byte[8];
            await peer.GetStream().ReadExactlyAsync(header, guard.Token);
            Assert.Equal(0x12, header[0]); // Actual SqlClient TDS PRELOGIN, no fake SQL success.
        }
        public void ClosePeers() { foreach (var peer in _peers) peer.Dispose(); _peers.Clear(); }
        public void Dispose() { ClosePeers(); _listener.Stop(); }
    }
}
