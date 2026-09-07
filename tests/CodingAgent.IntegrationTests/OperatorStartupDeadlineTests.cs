using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorStartupDeadlineTests
{
    private static readonly TimeSpan ObservationLimit = TimeSpan.FromSeconds(6);
    private const string Secret = "startup-config-secret-must-not-escape";

    [Fact]
    public void DefaultBudget_IsIndependentNinetySeconds()
    {
        var property = typeof(AgentCommandApprovalOperatorOptions).GetProperty("StartupTimeoutSeconds");
        Assert.NotNull(property);
        Assert.Equal(90, property.GetValue(new AgentCommandApprovalOperatorOptions()));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(121)]
    [InlineData(int.MaxValue)]
    public async Task EnabledValidator_RejectsInvalidBudgetBeforeConfiguration(int seconds)
    {
        var configuration = new ObservedConfiguration(() => throw new Exception(Secret));
        var validator = new CommandApprovalOperatorStartupValidator(Options(seconds), configuration);
        var error = await Record.ExceptionAsync(() => validator.StartAsync(CancellationToken.None));
        Assert.IsType<ArgumentOutOfRangeException>(error);
        Assert.Equal(0, configuration.AccessCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(90)]
    [InlineData(120)]
    public async Task ValidBudget_StillRejectsMissingIsolatedConnection(int seconds)
    {
        var validator = new CommandApprovalOperatorStartupValidator(Options(seconds), new ConfigurationBuilder().Build());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => validator.StartAsync(CancellationToken.None));
        Assert.Contains("ConnectionStrings:CodingAgentCommandApprovalOperator", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public async Task DisabledValidator_IgnoresConfigurationInvalidBudgetAndCancellation(int seconds)
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var configuration = new ObservedConfiguration(() => throw new Exception(Secret));
        var options = Options(seconds);
        options.Enabled = false;
        await new CommandApprovalOperatorStartupValidator(options, configuration).StartAsync(caller.Token);
        Assert.Equal(0, configuration.AccessCount);
    }

    [Fact]
    public async Task PreCanceledCaller_WinsBeforeConfiguration()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var configuration = new ObservedConfiguration(() => throw new Exception(Secret));
        var validator = new CommandApprovalOperatorStartupValidator(Options(1), configuration);
        var error = await Record.ExceptionAsync(() => validator.StartAsync(caller.Token));
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(0, configuration.AccessCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringConfiguration_PreservesCallerAndRedactsFailure(bool throws)
    {
        using var caller = new CancellationTokenSource();
        var configuration = new ObservedConfiguration(() =>
        {
            caller.Cancel();
            if (throws) throw new IOException(Secret);
            return null;
        });
        var error = await Record.ExceptionAsync(() =>
            new CommandApprovalOperatorStartupValidator(Options(1), configuration).StartAsync(caller.Token));
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.DoesNotContain(Secret, error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task ConfigurationFailureWithoutCancellation_RemainsSanitized()
    {
        var configuration = new ObservedConfiguration(() => throw new IOException(Secret));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CommandApprovalOperatorStartupValidator(Options(1), configuration).StartAsync(CancellationToken.None));
        Assert.Contains("IOException", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task WholeStartupBudget_CancelsActualSqlClientPrelogin()
    {
        using var peer = new PreloginBlackhole();
        using var caller = new CancellationTokenSource();
        var options = Options(1);
        var watch = Stopwatch.StartNew();
        var pending = Validator(options, peer.ConnectionString).StartAsync(caller.Token);
        try
        {
            await peer.AcceptPreloginAsync();
            // An in-flight startup owns its snapshot; later mutation must not extend admission.
            SetBudget(options, 120);
            AssertTimeout(await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit)));
            Assert.InRange(watch.Elapsed.TotalMilliseconds, 500, ObservationLimit.TotalMilliseconds);
            Assert.False(caller.IsCancellationRequested);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    [Fact]
    public async Task CallerCancelsActualSqlClientPrelogin_OriginalTokenWins()
    {
        using var peer = new PreloginBlackhole();
        using var caller = new CancellationTokenSource();
        var pending = Validator(Options(90), peer.ConnectionString).StartAsync(caller.Token);
        try
        {
            await peer.AcceptPreloginAsync();
            await caller.CancelAsync();
            var error = await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
            Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            Assert.DoesNotContain(Secret, error.ToString(), StringComparison.Ordinal);
            Assert.Null(error.InnerException);
        }
        finally { await SettleAsync(pending, peer, caller); }
    }

    // These seam tests model stage/cleanup completion, not successful live SQL admission.
    [Theory]
    [InlineData("permission")]
    [InlineData("connection-dispose")]
    [InlineData("coverage")]
    public async Task LateSuccessInAnyStage_IsRejectedAfterAwaitedCompletion(string delayedStage)
    {
        var stages = new List<string>();
        var error = await Record.ExceptionAsync(() => Budget(1, async token =>
        {
            foreach (var stage in new[] { "open", "permission", "connection-dispose", "coverage" })
            {
                if (stage == delayedStage) await ObserveCancellationAsync(token);
                stages.Add(stage);
            }
        }, CancellationToken.None));
        AssertTimeout(error);
        Assert.Equal(new[] { "open", "permission", "connection-dispose", "coverage" }, stages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredBudget_RedactsProviderOrForeignCancellationFailure(bool foreignCancellation)
    {
        using var foreign = new CancellationTokenSource();
        var error = await Record.ExceptionAsync(() => Budget(1, async token =>
        {
            await ObserveCancellationAsync(token);
            if (foreignCancellation) throw new OperationCanceledException(Secret, foreign.Token);
            throw new IOException(Secret);
        }, CancellationToken.None));
        AssertTimeout(error);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("provider-error")]
    [InlineData("deadline-and-caller")]
    public async Task CallerCancellation_HasPriorityAfterCoreCompletion(string outcome)
    {
        using var caller = new CancellationTokenSource();
        var invocations = 0;
        var error = await Record.ExceptionAsync(() => Budget(1, async token =>
        {
            invocations++;
            if (outcome == "deadline-and-caller") await ObserveCancellationAsync(token);
            await caller.CancelAsync();
            if (outcome != "success") throw new IOException(Secret);
        }, caller.Token));
        Assert.Equal(1, invocations);
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.DoesNotContain(Secret, error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_DoesNotAbandonOwnedCleanup(bool callerCancellation)
    {
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = false;
        var pending = Budget(callerCancellation ? 90 : 1, async token =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally
            {
                entered.SetResult();
                await release.Task;
                cleaned = true;
            }
        }, caller.Token);
        try
        {
            if (callerCancellation) await caller.CancelAsync();
            await entered.Task.WaitAsync(ObservationLimit);
            Assert.False(pending.IsCompleted);
            Assert.False(cleaned);
        }
        finally { release.TrySetResult(); }
        var error = await Record.ExceptionAsync(() => pending.WaitAsync(ObservationLimit));
        Assert.True(cleaned);
        if (callerCancellation)
            Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else AssertTimeout(error);
    }

    [Fact]
    public async Task OnTimeCompletion_IsInvokedOnceAndAdmitted()
    {
        var invocations = 0;
        await Budget(1, token =>
        {
            Assert.True(token.CanBeCanceled);
            Assert.False(token.IsCancellationRequested);
            invocations++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.Equal(1, invocations);
    }

    [Fact]
    public async Task PreCanceledBudget_DoesNotInvokeCore()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var invocations = 0;
        var error = await Record.ExceptionAsync(() => Budget(1, _ =>
        {
            invocations++;
            return Task.CompletedTask;
        }, caller.Token));
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(0, invocations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedFailure_IsNotMislabeledAsTimeout(bool foreignCancellation)
    {
        using var foreign = new CancellationTokenSource();
        Exception original = foreignCancellation
            ? new OperationCanceledException("synthetic safe cancellation", foreign.Token)
            : new InvalidOperationException("synthetic safe least-privilege rejection");
        var error = await Record.ExceptionAsync(() => Budget(90, _ => Task.FromException(original), CancellationToken.None));
        Assert.Same(original, error);
    }

    private static void AssertTimeout(Exception? error)
    {
        var failure = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("exceeded its startup deadline", failure.Message, StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
        foreach (var secret in new[] { Secret, "127.0.0.1", "SqlException", "PRELOGIN", "isolated_test_user" })
            Assert.DoesNotContain(secret, failure.ToString(), StringComparison.OrdinalIgnoreCase);
    }
    private static async Task ObserveCancellationAsync(CancellationToken token)
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    private static Task Budget(int seconds, Func<CancellationToken, Task> core, CancellationToken caller)
    {
        var method = typeof(CommandApprovalOperatorStartupValidator).GetMethod(
            "ExecuteWithDeadlineAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (Task)method.Invoke(null, [seconds, core, caller])!;
    }
    private static AgentCommandApprovalOperatorOptions Options(int seconds)
    {
        var options = new AgentCommandApprovalOperatorOptions { Enabled = true };
        SetBudget(options, seconds);
        return options;
    }
    // No-op only on the unmodified baseline, so the same test source builds and exercises old admission.
    private static void SetBudget(AgentCommandApprovalOperatorOptions options, int seconds) =>
        typeof(AgentCommandApprovalOperatorOptions).GetProperty("StartupTimeoutSeconds")?.SetValue(options, seconds);
    private static CommandApprovalOperatorStartupValidator Validator(AgentCommandApprovalOperatorOptions options, string connection) =>
        new(options, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgentCommandApprovalOperator"] = connection
        }).Build());
    private static async Task SettleAsync(Task pending, PreloginBlackhole peer, CancellationTokenSource caller)
    {
        peer.ClosePeers();
        await caller.CancelAsync();
        _ = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(pending.IsCompleted, "Owned SQL work must settle before disposing its fixture.");
    }
    private sealed class ObservedConfiguration(Func<string?> read) : IConfiguration
    {
        public int AccessCount { get; private set; }
        public string? this[string key] { get { AccessCount++; return read(); } set => throw new NotSupportedException(); }
        public IConfigurationSection GetSection(string key) { AccessCount++; var value = read(); return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build().GetSection(key); }
        public IEnumerable<IConfigurationSection> GetChildren() => throw new NotSupportedException();
        public IChangeToken GetReloadToken() => throw new NotSupportedException();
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
                InitialCatalog = "isolated_operator_startup_deadline",
                UserID = "isolated_test_user",
                Password = Secret,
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
            Assert.Equal(0x12, header[0]); // Real SqlClient PRELOGIN; no fake SQL admission.
        }
        public void ClosePeers() { foreach (var peer in _peers) peer.Dispose(); _peers.Clear(); }
        public void Dispose() { ClosePeers(); _listener.Stop(); }
    }
}
