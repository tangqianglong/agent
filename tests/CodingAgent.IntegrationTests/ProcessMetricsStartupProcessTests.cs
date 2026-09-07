using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ProcessMetricsStartupProcessTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("healthy-sequential")]
    [InlineData("healthy-concurrent")]
    [InlineData("blocked-sequential")]
    [InlineData("blocked-concurrent")]
    [InlineData("cancelled")]
    [InlineData("deadline")]
    [InlineData("cleanup-blocked")]
    [InlineData("cleanup-throws")]
    [InlineData("disabled")]
    [InlineData("dispose-throws")]
    public async Task HostLifecycle_OwnsProcessMetricInitializationAndResources(string mode) => AssertSuccess(await RunAsync(["--process-metrics-startup-probe", mode]), mode);

    [Theory]
    [InlineData("throw-first")]
    [InlineData("throw-last")]
    public async Task PublicationFault_DoesNotRunInConstructorOrLeakPartialMeter(string mode) => AssertSuccess(await RunAsync(["--process-metrics-startup-probe", mode]), mode);

    [Fact]
    public async Task FailedHost_DoesNotPreventIndependentReplacementProcess()
    {
        var failed = await RunAsync(["--process-metrics-startup-probe", "throw-first"]);
        AssertSuccess(failed, "throw-first");
        var replacement = await RunAsync(["--process-metrics-startup-probe", "healthy-concurrent"]);
        AssertSuccess(replacement, "healthy-concurrent");
        Assert.NotEqual(failed.ProcessId, replacement.ProcessId);
    }

    [Fact]
    public async Task PreexistingMetrics_CannotMasqueradeAsColdEvidence()
    {
        var result = await RunAsync(["--process-metrics-startup-probe", "preexisting"]);
        Assert.Equal(65, result.ExitCode);
        Assert.Equal("preexisting-process-metrics", Assert.Single(result.Records).GetProperty("code").GetString());
        Assert.Empty(result.Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UnsupportedInvocation_DoesNotStartHost(int variant)
    {
        string[] args = variant switch
        {
            0 => ["--process-metrics-startup-probe"],
            1 => ["--process-metrics-startup-probe", "unknown"],
            _ => ["--process-metrics-startup-probe", "healthy-concurrent", "extra"]
        };
        var result = await RunAsync(args);
        Assert.Equal(64, result.ExitCode);
        Assert.Empty(result.Records);
        Assert.Equal("unsupported process metrics startup probe invocation" + Environment.NewLine, result.Error);
    }

    private static void AssertSuccess(ProbeResult result, string mode)
    {
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        Assert.Equal("cold", result.Records[0].GetProperty("phase").GetString());
        var constructed = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "constructed");
        Assert.Equal(0, constructed.GetProperty("published").GetInt32());
        Assert.Equal(0, constructed.GetProperty("attempts").GetInt32());
        Assert.False(constructed.GetProperty("processResource").GetBoolean());
        var rejected = mode.StartsWith("throw-", StringComparison.Ordinal) || mode.StartsWith("cleanup-", StringComparison.Ordinal) || mode is "cancelled" or "deadline";
        if (rejected)
        {
            var failure = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "rejected");
            Assert.Equal(0, failure.GetProperty("workloadStarts").GetInt32());
            Assert.Equal(0, failure.GetProperty("addresses").GetInt32());
            Assert.False(failure.GetProperty("applicationStarted").GetBoolean());
            Assert.Equal(1, failure.GetProperty("attempts").GetInt32());
            var retained = mode is "cancelled" or "deadline" or "cleanup-blocked";
            Assert.Equal(retained ? 1 : 0, failure.GetProperty("retained").GetInt32());
            if (retained)
            {
                var deferred = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "deferred-dispose");
                Assert.Equal(1, deferred.GetProperty("retained").GetInt32());
                Assert.False(deferred.GetProperty("processHandleClosed").GetBoolean());
            }
            var settled = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "settled");
            Assert.False(settled.GetProperty("initialized").GetBoolean());
            Assert.False(settled.GetProperty("processResource").GetBoolean());
            Assert.True(settled.GetProperty("processHandleClosed").GetBoolean());
            Assert.True(settled.GetProperty("originalFailurePreserved").GetBoolean());
            Assert.Equal(0, settled.GetProperty("retained").GetInt32());
            Assert.Equal(settled.GetProperty("published").GetInt32(), settled.GetProperty("completed").GetInt32());
        }
        else
        {
            var started = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "started");
            Assert.Equal(1, started.GetProperty("workloadStarts").GetInt32());
            Assert.Equal(1, started.GetProperty("addresses").GetInt32());
            Assert.True(started.GetProperty("applicationStarted").GetBoolean());
            Assert.Equal(200, started.GetProperty("httpStatus").GetInt32());
            Assert.Equal(mode == "disabled" ? 0 : 1, started.GetProperty("attempts").GetInt32());
            if (mode == "disabled") Assert.Equal(0, started.GetProperty("published").GetInt32());
            if (mode == "dispose-throws")
            {
                var disposed = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "dispose-fault");
                Assert.True(disposed.GetProperty("processHandleClosed").GetBoolean());
                Assert.False(disposed.GetProperty("processResource").GetBoolean());
            }
        }
        var cleanup = result.Records[^1];
        Assert.Equal("cleanup", cleanup.GetProperty("phase").GetString());
        Assert.True(cleanup.GetProperty("hostDisposed").GetBoolean());
        Assert.True(cleanup.GetProperty("workerJoined").GetBoolean());
        Assert.True(cleanup.GetProperty("processHandleClosed").GetBoolean());
        Assert.Equal(0, cleanup.GetProperty("retained").GetInt32());
    }

    private async Task<ProbeResult> RunAsync(string[] args)
    {
        var start = new ProcessStartInfo
        {
            FileName = ResolveDotnetHost(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add(typeof(ProcessMetricsStartupProcessTests).Assembly.Location);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Probe process did not start.");
        var processId = process.Id;
        var error = ReadBoundedErrorAsync(process.StandardError);
        var records = new List<JsonElement>();
        try
        {
            while (await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40)) is { } line)
            {
                Assert.InRange(line.Length, 1, 4096);
                Assert.True(records.Count < 8);
                using var document = JsonDocument.Parse(line);
                var record = document.RootElement.Clone();
                Assert.Equal(processId, record.GetProperty("pid").GetInt32());
                Assert.DoesNotContain("secret", line, StringComparison.Ordinal);
                output.WriteLine($"Process metrics startup child {processId}: {line}");
                records.Add(record);
                if (record.GetProperty("phase").GetString() == "blocked")
                {
                    Assert.Equal(1, record.GetProperty("retained").GetInt32());
                    Assert.Equal(0, record.GetProperty("workloadStarts").GetInt32());
                    Assert.False(record.GetProperty("applicationStarted").GetBoolean());
                    var control = args[1] == "cancelled" ? "cancel" : args[1] is "deadline" or "cleanup-blocked" ? "wait" : "release";
                    await process.StandardInput.WriteLineAsync(control);
                    await process.StandardInput.FlushAsync();
                    process.StandardInput.Close();
                }
                if (record.GetProperty("phase").GetString() == "cleanup")
                {
                    Assert.Equal(0, record.GetProperty("retained").GetInt32());
                    Assert.True(record.GetProperty("workerJoined").GetBoolean());
                    Assert.True(record.GetProperty("hostDisposed").GetBoolean());
                }
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return new(processId, process.ExitCode, records.ToArray(), await error.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private static async Task<string> ReadBoundedErrorAsync(TextReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer)) != 0)
        {
            if (text.Length + read > 8192) throw new InvalidOperationException("Probe stderr exceeded limit.");
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    private static string ResolveDotnetHost()
    {
        var configured = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (configured is not null)
        {
            Assert.True(Path.IsPathFullyQualified(configured) && File.Exists(configured));
            return configured;
        }
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var root = runtime.Parent?.Parent?.Parent?.FullName ?? throw new InvalidOperationException("Runtime root missing.");
        var host = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        Assert.True(File.Exists(host));
        return host;
    }

    private sealed record ProbeResult(int ProcessId, int ExitCode, JsonElement[] Records, string Error);
}
