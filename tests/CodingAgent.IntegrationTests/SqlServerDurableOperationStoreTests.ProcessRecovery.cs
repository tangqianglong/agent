using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerDurableOperationStoreTests
{
    [SqlServerConfiguredTheory]
    [InlineData(DurableOperationStatus.Dispatched)]
    [InlineData(DurableOperationStatus.Observed)]
    [InlineData(DurableOperationStatus.Verified)]
    public async Task ProcessTermination_RecoversCommittedStateWithoutRedispatch(DurableOperationStatus status)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "process-recovery-" + status);
        var request = new SqlServerDurableOperationProcessProbe.Request(foundation.Lease, definition);

        var committed = await RunOperationProcessAsync(connectionString, request, status, terminate: true);
        Assert.Equal("committed", committed.Marker);
        Assert.True(committed.DispatchGranted);
        Assert.True(committed.DispatchOwnedByCurrentLease);
        Assert.Equal(status, committed.Snapshot.Status);
        Assert.Equal(1, committed.Snapshot.DispatchCount);
        Assert.Equal(SqlServerDurableOperationProcessProbe.DispatchIdentity, committed.Snapshot.ExternalIdentity);
        Assert.Equal(status == DurableOperationStatus.Dispatched ? null : SqlServerDurableOperationProcessProbe.Receipt,
            committed.Snapshot.ReceiptJson);
        Assert.Equal(status == DurableOperationStatus.Dispatched ? null : SqlServerDurableOperationProcessProbe.ReceiptHash,
            committed.Snapshot.ReceiptHash);

        // New executable invocation, after forced termination and confirmed exit of the writer process.
        var recovered = await RunOperationProcessAsync(connectionString, request, status, terminate: false);
        Assert.Equal("recovered", recovered.Marker);
        Assert.NotEqual(committed.InstanceId, recovered.InstanceId);
        Assert.False(recovered.DispatchGranted);
        Assert.True(recovered.DispatchOwnedByCurrentLease);
        Assert.Equal(committed.Snapshot, recovered.Snapshot);
        Assert.Equal(1, await ScalarAsync<int>(connectionString,
            "SELECT DispatchCount FROM agent.AgentActionOperations;"));
        Assert.Equal(status == DurableOperationStatus.Dispatched ? 0 : 1,
            await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionObservations;"));
        Assert.Equal(status == DurableOperationStatus.Dispatched ? 2 : status == DurableOperationStatus.Observed ? 3 : 4,
            await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperationEvents;"));
    }

    private async Task<SqlServerDurableOperationProcessProbe.Checkpoint> RunOperationProcessAsync(
        string connectionString, SqlServerDurableOperationProcessProbe.Request request,
        DurableOperationStatus status, bool terminate)
    {
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var hostRoot = runtime.Parent?.Parent?.Parent?.FullName ?? throw new InvalidOperationException("Runtime root missing.");
        var host = Path.Combine(hostRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        Assert.True(File.Exists(host), "Current runtime dotnet host missing.");
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add(typeof(SqlServerDurableOperationStoreTests).Assembly.Location);
        start.ArgumentList.Add(SqlServerDurableOperationProcessProbe.Switch);
        start.ArgumentList.Add(terminate ? "commit" : "recover");
        start.ArgumentList.Add(status.ToString());
        start.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
                     "TEMP", "TMP", "TMPDIR", "DOTNET_CLI_HOME", "DOTNET_ROOT", "DOTNET_ROOT_X64" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        // Pass only the owned fixture connection string, not the master string or unrelated secret environment.
        // The inherited OS/SQL identity is unchanged: this is process recovery, not a least-privilege test.
        start.Environment[SqlServerDurableOperationProcessProbe.ConnectionVariable] = connectionString;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("SQL probe did not start.");
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotNull(line);
            Assert.InRange(line.Length, 1, 16_384);
            var checkpoint = JsonSerializer.Deserialize<SqlServerDurableOperationProcessProbe.Checkpoint>(line);
            Assert.NotNull(checkpoint);
            Assert.Equal(process.Id, checkpoint.ProcessId);
            Assert.NotEqual(Environment.ProcessId, checkpoint.ProcessId);
            if (terminate)
            {
                Assert.False(process.HasExited, "Writer must remain alive until forced termination.");
                process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (terminate) Assert.NotEqual(0, process.ExitCode);
            else Assert.Equal(0, process.ExitCode);
            Assert.Empty(await error.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Empty(await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            output.WriteLine($"SQL operation {status}: mode={(terminate ? "kill" : "recover")}, pid={process.Id}, " +
                $"instance={checkpoint.InstanceId}, exit={process.ExitCode}, dispatchGranted={checkpoint.DispatchGranted}.");
            return checkpoint;
        }
        finally
        {
            // Only the exact child we created is eligible; no process-name scans or externally supplied PIDs.
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }
}
