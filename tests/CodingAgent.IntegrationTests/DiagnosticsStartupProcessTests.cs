using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class DiagnosticsStartupProcessTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("healthy-sequential")]
    [InlineData("healthy-concurrent")]
    [InlineData("blocked-sequential")]
    [InlineData("blocked-concurrent")]
    [InlineData("cancelled")]
    [InlineData("deadline")]
    [InlineData("disabled-poison")]
    public async Task HostStartup_EnforcesInitializationBarrier(string mode) => AssertSuccess(await RunAsync(["--diagnostics-startup-probe", mode]), mode);

    [Theory]
    [InlineData("poison-first")]
    [InlineData("poison-last")]
    public async Task PoisonedInitializer_PreventsHostWorkloadAndListenerStartup(string mode) => AssertSuccess(await RunAsync(["--diagnostics-startup-probe", mode]), mode);

    [Fact]
    public async Task FailedInitializer_DoesNotPoisonAReplacementProcess()
    {
        var rejected = await RunAsync(["--diagnostics-startup-probe", "poison-first"]);
        AssertSuccess(rejected, "poison-first");
        var replacement = await RunAsync(["--diagnostics-startup-probe", "healthy-concurrent"]);
        AssertSuccess(replacement, "healthy-concurrent");
        Assert.NotEqual(rejected.ProcessId, replacement.ProcessId);
    }

    [Fact]
    public async Task PrewarmedProcess_CannotPassAsColdEvidence()
    {
        var result = await RunAsync(["--diagnostics-startup-probe", "prewarmed"]);
        Assert.Equal(65, result.ExitCode);
        Assert.Equal("failure", Assert.Single(result.Records).GetProperty("phase").GetString());
        Assert.Equal("prewarmed-instruments", result.Records[0].GetProperty("code").GetString());
        Assert.Empty(result.Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UnsupportedInvocation_IsRejectedWithoutStartingHost(int variant)
    {
        string[] args = variant switch
        {
            0 => ["--diagnostics-startup-probe"],
            1 => ["--diagnostics-startup-probe", "unknown"],
            _ => ["--diagnostics-startup-probe", "healthy-concurrent", "extra"]
        };
        var result = await RunAsync(args);
        Assert.Equal(64, result.ExitCode);
        Assert.Empty(result.Records);
        Assert.Equal("unsupported diagnostics startup probe invocation" + Environment.NewLine, result.Error);
    }

    private static void AssertSuccess(ProbeResult result, string mode)
    {
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        Assert.Equal("cold", result.Records[0].GetProperty("phase").GetString());
        Assert.Equal(0, result.Records[0].GetProperty("published").GetInt32());
        Assert.Equal("cleanup", result.Records[^1].GetProperty("phase").GetString());
        var rejected = mode.StartsWith("poison-", StringComparison.Ordinal) || mode is "cancelled" or "deadline" or "disabled-poison";
        if (rejected)
        {
            var failure = Assert.Single(result.Records, r => r.GetProperty("phase").GetString() == "rejected");
            Assert.Equal(0, failure.GetProperty("workloadStarts").GetInt32());
            Assert.Equal(0, failure.GetProperty("addresses").GetInt32());
            Assert.False(failure.GetProperty("applicationStarted").GetBoolean());
            Assert.Equal(mode is "cancelled" or "deadline" ? 1 : 0, failure.GetProperty("retained").GetInt32());
            Assert.Equal(1, failure.GetProperty("attempts").GetInt32());
            if (mode == "poison-last") Assert.True(failure.GetProperty("published").GetInt32() > 1);
            if (mode == "poison-first") Assert.Equal(1, failure.GetProperty("published").GetInt32());
            var settled = Assert.Single(result.Records, r => r.GetProperty("phase").GetString() == "settled");
            Assert.True(settled.GetProperty("originalFailurePreserved").GetBoolean());
            Assert.Equal(mode is "cancelled" or "deadline", settled.GetProperty("initialized").GetBoolean());
            Assert.Equal(0, settled.GetProperty("retained").GetInt32());
            Assert.Equal(1, settled.GetProperty("attempts").GetInt32());
        }
        else
        {
            var started = Assert.Single(result.Records, r => r.GetProperty("phase").GetString() == "started");
            Assert.Equal(1, started.GetProperty("workloadStarts").GetInt32());
            Assert.Equal(1, started.GetProperty("addresses").GetInt32());
            Assert.True(started.GetProperty("applicationStarted").GetBoolean());
            Assert.True(started.GetProperty("initialized").GetBoolean());
            Assert.Equal(200, started.GetProperty("httpStatus").GetInt32());
            Assert.Equal(0, started.GetProperty("retained").GetInt32());
            Assert.Equal(1, started.GetProperty("attempts").GetInt32());
        }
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
        start.ArgumentList.Add(typeof(DiagnosticsStartupProcessTests).Assembly.Location);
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
                output.WriteLine($"Diagnostics startup child {processId}: {line}");
                records.Add(record);
                if (record.GetProperty("phase").GetString() == "blocked")
                {
                    Assert.Equal(1, record.GetProperty("retained").GetInt32());
                    Assert.Equal(0, record.GetProperty("workloadStarts").GetInt32());
                    Assert.False(record.GetProperty("applicationStarted").GetBoolean());
                    var control = args[1] == "cancelled" ? "cancel" : args[1] == "deadline" ? "wait" : "release";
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
