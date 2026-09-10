using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.Observability;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using Phase = CodingAgent.Application.Observability.AgentOperatorRevocationDiagnostics.Phase;
using Outcome = CodingAgent.Application.Observability.AgentOperatorRevocationDiagnostics.Outcome;

namespace CodingAgent.IntegrationTests;

public sealed class OperatorRevocationDisposalTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private const string Id = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    [Theory]
    [InlineData("active-caller")]
    [InlineData("active-deadline")]
    [InlineData("queued-one")]
    [InlineData("queued-many")]
    [InlineData("idle")]
    [InlineData("rejected-input")]
    public async Task FreshProcess_DisposalPreservesOwnedOperationsAndClosesAdmission(string scenario)
    {
        // The regression can strand old SemaphoreSlim waiters. Contain that failure
        // in an owned fresh process, not the main test host's tasks or accounting.
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var host = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName,
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add(typeof(OperatorRevocationDisposalTests).Assembly.Location);
        start.ArgumentList.Add("--operator-revocation-disposal-probe");
        start.ArgumentList.Add(scenario);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var text = await stdout.WaitAsync(Limit);
            Assert.Empty(await stderr.WaitAsync(Limit));
            output.WriteLine(text);
            Assert.InRange(text.Length, 1, 4096);
            using var result = JsonDocument.Parse(text);
            Assert.Equal(process.Id, result.RootElement.GetProperty("pid").GetInt32());
            Assert.Equal(scenario, result.RootElement.GetProperty("scenario").GetString());
            Assert.Equal(0, process.ExitCode);
            Assert.Equal("settled", result.RootElement.GetProperty("phase").GetString());
            Assert.Equal(0, result.RootElement.GetProperty("queued").GetInt64());
            Assert.Equal(0, result.RootElement.GetProperty("querying").GetInt64());
            Assert.True(result.RootElement.GetProperty("gateDisposed").GetBoolean());
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(Limit);
            }
        }
    }

    internal static async Task<int> RunProbeAsync(string[] args)
    {
        if (args.Length != 2 || args[1] is not
            ("active-caller" or "active-deadline" or "queued-one" or "queued-many" or "idle" or "rejected-input"))
            return 64;
        var evidence = new Dictionary<string, object?> { ["pid"] = Environment.ProcessId, ["scenario"] = args[1] };
        var exit = 0;
        try
        {
            if (args[1].StartsWith("active-", StringComparison.Ordinal))
                await ActiveAsync(args[1] == "active-caller", evidence);
            else if (args[1].StartsWith("queued-", StringComparison.Ordinal))
                await QueuedAsync(args[1] == "queued-one" ? 1 : 8, evidence);
            else
                await IdleAsync(args[1] == "rejected-input", evidence);
            evidence["phase"] = "settled";
        }
        catch (Exception error)
        {
            evidence["phase"] = "failed";
            evidence["errorType"] = error.GetType().Name; // No message, SQL configuration or credential output.
            exit = 65;
        }
        evidence["queued"] = AgentOperatorRevocationDiagnostics.ReadInFlight(Phase.Queue);
        evidence["querying"] = AgentOperatorRevocationDiagnostics.ReadInFlight(Phase.Query);
        Console.WriteLine(JsonSerializer.Serialize(evidence));
        return exit;
    }

    private static async Task ActiveAsync(bool cancelCaller, Dictionary<string, object?> evidence)
    {
        using var peer = new PreloginPeer();
        using var source = Source(peer.ConnectionString, cancelCaller ? 30 : 1);
        using var caller = new CancellationTokenSource();
        var pending = source.GetRevocationsAsync([Id], caller.Token);
        try
        {
            await peer.AcceptAsync();
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, AgentOperatorRevocationDiagnostics.ReadInFlight(Phase.Query));
            await ConcurrentDisposeAsync(source);
            Assert.False(pending.IsCompleted); // Dispose neither waits on nor abandons/cancels the owned query.
            await Assert.ThrowsAsync<ObjectDisposedException>(() => source.GetRevocationsAsync([Id], CancellationToken.None));
            if (cancelCaller) await caller.CancelAsync();
            var failure = await Record.ExceptionAsync(() => pending.WaitAsync(Limit));
            evidence["terminalException"] = failure?.GetType().Name;
            evidence["gateDisposed"] = IsGateDisposed(source);
            Assert.True(pending.IsCompleted);
            if (cancelCaller)
            {
                var canceled = Assert.IsAssignableFrom<OperationCanceledException>(failure);
                Assert.Equal(caller.Token, canceled.CancellationToken);
            }
            else
            {
                Assert.IsType<CodingAgent.Api.Security.CommandApprovalOperatorCredentialRevocationUnavailableException>(failure);
                Assert.False(caller.IsCancellationRequested);
            }
            Assert.True(IsGateDisposed(source));
            Assert.Equal(1, AgentOperatorRevocationDiagnostics.ReadCompleted(Phase.Query,
                cancelCaller ? Outcome.CallerCanceled : Outcome.Deadline));
            Assert.Equal(0, AgentOperatorRevocationDiagnostics.ReadCompleted(Phase.Query, Outcome.Succeeded));
        }
        finally
        {
            await caller.CancelAsync();
            peer.Dispose();
            _ = await Record.ExceptionAsync(() => pending.WaitAsync(Limit));
            Assert.True(pending.IsCompleted, "Owned SQL operation failed to settle after peer shutdown.");
        }
    }

    private static async Task QueuedAsync(int count, Dictionary<string, object?> evidence)
    {
        using var peer = new PreloginPeer();
        using var source = Source(peer.ConnectionString, 30);
        using var caller = new CancellationTokenSource();
        var gate = OperatorRevocationTelemetryTests.Gate(source);
        await gate.WaitAsync(); // Controlled holder; no database operation is running.
        var pending = Enumerable.Range(0, count).Select(_ => source.GetRevocationsAsync([Id], caller.Token)).ToArray();
        Assert.All(pending, task => Assert.False(task.IsCompleted));
        Assert.Equal(count, AgentOperatorRevocationDiagnostics.ReadInFlight(Phase.Queue));
        await ConcurrentDisposeAsync(source);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => source.GetRevocationsAsync([Id], CancellationToken.None));
        var releaseFailure = Record.Exception(() => gate.Release());
        evidence["holderReleaseException"] = releaseFailure?.GetType().Name;
        // On old code this assertion ends the fresh process with all stranded
        // managed waiters contained there; never detach a live SQL operation.
        Assert.Null(releaseFailure);
        var failures = await Task.WhenAll(pending.Select(task => Record.ExceptionAsync(() => task.WaitAsync(Limit))));
        Assert.All(pending, task => Assert.True(task.IsCompleted));
        Assert.All(failures, failure => Assert.IsType<ObjectDisposedException>(failure));
        Assert.False(peer.HasPendingConnection); // No queued call crossed the query-admission close barrier.
        Assert.Equal(count, AgentOperatorRevocationDiagnostics.ReadCompleted(Phase.Queue, Outcome.Unavailable));
        Assert.Equal(0, AgentOperatorRevocationDiagnostics.ReadCompleted(Phase.Query, Outcome.Succeeded));
        evidence["gateDisposed"] = IsGateDisposed(source);
        Assert.True(IsGateDisposed(source));
    }

    private static async Task IdleAsync(bool rejectInputs, Dictionary<string, object?> evidence)
    {
        using var peer = new PreloginPeer();
        using var source = Source(peer.ConnectionString, 30);
        if (rejectInputs)
        {
            for (var i = 0; i < 3; i++)
            {
                await Assert.ThrowsAsync<ArgumentNullException>(() => source.GetRevocationsAsync(null!, CancellationToken.None));
                await Assert.ThrowsAsync<ArgumentException>(() => source.GetRevocationsAsync(["invalid"], CancellationToken.None));
                using var caller = new CancellationTokenSource();
                caller.Cancel();
                var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetRevocationsAsync([Id], caller.Token));
                Assert.Equal(caller.Token, failure.CancellationToken);
            }
        }
        await ConcurrentDisposeAsync(source);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => source.GetRevocationsAsync([Id], CancellationToken.None));
        Assert.False(peer.HasPendingConnection);
        evidence["gateDisposed"] = IsGateDisposed(source);
        Assert.True(IsGateDisposed(source));
    }

    private static Task ConcurrentDisposeAsync(IDisposable source) =>
        Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(source.Dispose))).WaitAsync(Limit);
    private static bool IsGateDisposed(SqlServerCommandApprovalOperatorCredentialRevocationSource source)
    {
        var gate = OperatorRevocationTelemetryTests.Gate(source);
        try
        {
            if (gate.Wait(0)) gate.Release();
            return false;
        }
        catch (ObjectDisposedException) { return true; }
    }
    private static SqlServerCommandApprovalOperatorCredentialRevocationSource Source(string connectionString, int seconds) =>
        new(connectionString, new AgentCommandApprovalOperatorOptions { QueryTimeoutSeconds = seconds });

    private sealed class PreloginPeer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private TcpClient? _peer;
        public string ConnectionString { get; }
        public bool HasPendingConnection => _listener.Pending();
        public PreloginPeer()
        {
            _listener.Start();
            ConnectionString = new SqlConnectionStringBuilder
            {
                DataSource = $"tcp:127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}",
                InitialCatalog = "isolated_disposal_test",
                UserID = "isolated_test_user",
                Password = "not-a-real-sql-credential",
                Encrypt = true,
                TrustServerCertificate = false,
                Pooling = false,
                ConnectRetryCount = 0,
                ConnectTimeout = 12
            }.ConnectionString;
        }
        public async Task AcceptAsync()
        {
            using var guard = new CancellationTokenSource(Limit);
            _peer = await _listener.AcceptTcpClientAsync(guard.Token);
            var header = new byte[8];
            await _peer.GetStream().ReadExactlyAsync(header, guard.Token);
            Assert.Equal(0x12, header[0]); // Actual SqlClient TDS PRELOGIN, no SQL server or authority mock.
        }
        public void Dispose() { _peer?.Dispose(); _listener.Stop(); }
    }
}
