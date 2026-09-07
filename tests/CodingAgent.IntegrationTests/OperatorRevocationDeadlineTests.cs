using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Security;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorRevocationDeadlineTests
{
    private const string CredentialId = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string Key = "deadline-operator-test-key-material-at-least-32-bytes";
    private static readonly TimeSpan ObservationLimit = TimeSpan.FromSeconds(5);
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(31)]
    public void Constructor_RejectsUnboundedOrInvalidBudget(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var source = CreateSource(seconds);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    public void Constructor_AcceptsExistingStartupBounds(int seconds)
    {
        using var source = CreateSource(seconds);
        Assert.Equal(1, Gate(source).CurrentCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task QueuedLookups_ExpireWithoutReleasingAnotherHolder(int waiters)
    {
        using var source = CreateSource();
        using var caller = new CancellationTokenSource();
        var gate = Gate(source);
        await gate.WaitAsync();
        var pending = Enumerable.Range(0, waiters)
            .Select(_ => source.GetRevocationsAsync([CredentialId], caller.Token)).ToArray();
        try
        {
            var exceptions = await Task.WhenAll(pending.Select(ObserveAsync));
            foreach (var exception in exceptions)
                Assert.IsType<CommandApprovalOperatorCredentialRevocationUnavailableException>(exception);
            Assert.False(caller.IsCancellationRequested);
            Assert.Equal(0, gate.CurrentCount);
            Assert.Equal(0L, Watermark(source));
        }
        finally
        {
            await caller.CancelAsync();
            foreach (var task in pending) await SettleAsync(task);
            Assert.Equal(0, gate.CurrentCount);
            gate.Release();
        }
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellation_PreservesOriginalTokenAndGateOwnership(bool preCanceled)
    {
        using var source = CreateSource();
        using var caller = new CancellationTokenSource();
        var gate = Gate(source);
        await gate.WaitAsync();
        if (preCanceled) caller.Cancel();
        var pending = source.GetRevocationsAsync([CredentialId], caller.Token);
        try
        {
            if (!preCanceled)
            {
                Assert.False(pending.IsCompleted);
                await caller.CancelAsync();
            }
            var exception = Assert.IsAssignableFrom<OperationCanceledException>(await ObserveAsync(pending));
            Assert.Equal(caller.Token, exception.CancellationToken);
            Assert.Equal(0, gate.CurrentCount);
        }
        finally
        {
            await caller.CancelAsync();
            await SettleAsync(pending);
            gate.Release();
        }
    }

    [Theory]
    [InlineData("middleware")]
    [InlineData("health")]
    [InlineData("grant")]
    public async Task QueueDeadline_PropagatesFailClosedWithoutAuthorizationOrStore(string boundary)
    {
        using var source = CreateSource();
        using var caller = new CancellationTokenSource();
        var options = new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            CredentialRevocationMode = CommandApprovalOperatorCredentialRevocationMode.SqlServer,
            Credentials = [new AgentCommandApprovalOperatorCredentialOptions
            {
                ApiKey = Key, CredentialIdSha256 = CredentialId,
                ActorSha256 = new string('a', 64), ProjectScopeSha256 = new string('b', 64),
                Role = CommandApprovalOperatorRole.Approver,
                NotBeforeUtc = Now.AddHours(-1), ExpiresAtUtc = Now.AddHours(1)
            }]
        };
        var resolver = new CommandApprovalOperatorCredentialResolver(options, new Clock(), source);
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/operator/command-approvals";
        context.Request.Headers[options.ApiKeyHeaderName] = Key;
        context.Request.Headers["Idempotency-Key"] = "deadline-operator-decision";
        context.RequestAborted = caller.Token;
        using var response = new MemoryStream();
        context.Response.Body = response;
        var store = new CountingStore();
        var nextCalls = 0;
        var gate = Gate(source);
        await gate.WaitAsync();
        async Task InvokeAsync()
        {
            if (boundary == "middleware")
            {
                await new CommandApprovalOperatorAuthenticationMiddleware(
                    _ => { nextCalls++; return Task.CompletedTask; }, resolver).InvokeAsync(context);
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
                Assert.Equal("1", context.Response.Headers.RetryAfter.ToString());
                Assert.False(context.Response.Headers.ContainsKey("WWW-Authenticate"));
            }
            else if (boundary == "health")
            {
                var health = await new CommandApprovalOperatorCredentialHealthCheck(resolver)
                    .CheckHealthAsync(new HealthCheckContext(), caller.Token);
                Assert.Equal(HealthStatus.Unhealthy, health.Status);
            }
            else
            {
                var controller = new CommandApprovalOperatorController(store, resolver, options)
                { ControllerContext = new ControllerContext { HttpContext = context } };
                var request = new CommandApprovalDecisionRequest(Guid.NewGuid(), Guid.NewGuid(),
                    Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now, "operator-reviewed");
                var result = await controller.GrantAsync(Guid.NewGuid(), request, caller.Token);
                Assert.Equal(503, Assert.IsType<ObjectResult>(result.Result).StatusCode);
            }
        }
        var pending = InvokeAsync();
        try
        {
            Assert.Null(await ObserveAsync(pending));
            Assert.Equal(0, nextCalls);
            Assert.Equal(0, store.CallCount);
            Assert.False(caller.IsCancellationRequested);
            Assert.Equal(0L, Watermark(source));
        }
        finally
        {
            await caller.CancelAsync();
            await SettleAsync(pending);
            Assert.Equal(0, gate.CurrentCount);
            gate.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealSqlClient_StalledPreloginObservesDeadlineOrCaller(bool cancelCaller)
    {
        using var blackhole = new PreloginBlackhole();
        using var source = CreateSource(cancelCaller ? 30 : 1, blackhole.ConnectionString);
        using var caller = new CancellationTokenSource();
        var watch = Stopwatch.StartNew();
        var pending = source.GetRevocationsAsync([CredentialId], caller.Token);
        try
        {
            await blackhole.AcceptPreloginAsync();
            Assert.False(pending.IsCompleted);
            if (cancelCaller) await caller.CancelAsync();
            var exception = await ObserveAsync(pending);
            if (cancelCaller)
            {
                var canceled = Assert.IsAssignableFrom<OperationCanceledException>(exception);
                Assert.Equal(caller.Token, canceled.CancellationToken);
            }
            else
            {
                Assert.IsType<CommandApprovalOperatorCredentialRevocationUnavailableException>(exception);
                Assert.False(caller.IsCancellationRequested);
                Assert.True(watch.Elapsed < ObservationLimit, $"Elapsed {watch.Elapsed}");
            }
            Assert.Equal(1, Gate(source).CurrentCount);
            Assert.Equal(0L, Watermark(source));
        }
        finally
        {
            await caller.CancelAsync();
            blackhole.Dispose();
            await SettleAsync(pending);
        }
    }

    [Fact]
    public async Task ConsecutiveOpenTimeouts_RecoverGateWithFreshPerCallBudget()
    {
        using var blackhole = new PreloginBlackhole();
        using var source = CreateSource(1, blackhole.ConnectionString);
        using var caller = new CancellationTokenSource();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var watch = Stopwatch.StartNew();
            var pending = source.GetRevocationsAsync([CredentialId], caller.Token);
            try
            {
                await blackhole.AcceptPreloginAsync();
                Assert.IsType<CommandApprovalOperatorCredentialRevocationUnavailableException>(await ObserveAsync(pending));
                Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(500), $"Budget reused: {watch.Elapsed}");
                Assert.True(watch.Elapsed < ObservationLimit, $"Elapsed {watch.Elapsed}");
                Assert.Equal(1, Gate(source).CurrentCount);
                Assert.Equal(0L, Watermark(source));
            }
            finally
            {
                blackhole.ClosePeers();
                if (!pending.IsCompleted) await caller.CancelAsync();
                await SettleAsync(pending);
            }
        }
        Assert.False(caller.IsCancellationRequested);
    }

    private static SqlServerCommandApprovalOperatorCredentialRevocationSource CreateSource(
        int seconds = 1, string? connectionString = null) => new(
        connectionString ?? "Server=127.0.0.1,1;Database=deadline_test;Integrated Security=true;Encrypt=true;Connect Timeout=12;Pooling=false;ConnectRetryCount=0",
        new AgentCommandApprovalOperatorOptions { QueryTimeoutSeconds = seconds });

    private static SemaphoreSlim Gate(SqlServerCommandApprovalOperatorCredentialRevocationSource source) =>
        (SemaphoreSlim)typeof(SqlServerCommandApprovalOperatorCredentialRevocationSource)
            .GetField("_queryGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(source)!;
    private static long Watermark(SqlServerCommandApprovalOperatorCredentialRevocationSource source) =>
        (long)typeof(SqlServerCommandApprovalOperatorCredentialRevocationSource)
            .GetField("_highWatermark", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(source)!;
    private static Task<Exception?> ObserveAsync(Task pending) =>
        Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
    private static async Task SettleAsync(Task pending)
    {
        // Never dispose a source with an owned SQL operation still in flight.
        _ = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(pending.IsCompleted, "SQL operation did not settle after local peer shutdown/cancellation.");
    }
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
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
                InitialCatalog = "isolated_deadline_test",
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
            Assert.Equal(0x12, header[0]); // Actual TDS PRELOGIN, not a mocked SqlClient task.
        }
        public void ClosePeers()
        {
            foreach (var peer in _peers) peer.Dispose();
            _peers.Clear();
        }
        public void Dispose()
        {
            ClosePeers();
            _listener.Stop();
        }
    }
    private sealed class CountingStore : ICommandApprovalOperatorStore
    {
        public int CallCount { get; private set; }
        public Task<CommandApprovalOperatorPage> ListPendingAsync(string scope, string? cursor,
            int pageSize, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new CommandApprovalOperatorPage([], null));
        }
        public Task<CommandApprovalOperatorDetail?> GetAsync(Guid approvalId, string scope,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<CommandApprovalOperatorDetail?>(null);
        }
        public Task<CommandApprovalDecisionResponse> DecideAsync(CommandApprovalDecisionCommand command,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new CommandApprovalDecisionResponse(command.ApprovalId,
                command.OperationId, command.DecisionStatus, Now, Now, false, AgentJobStatus.Queued, Now, true));
        }
    }
}
