using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SelfDiagnosticsStartupProcessTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("healthy-sequential")]
    [InlineData("healthy-concurrent")]
    [InlineData("blocked-sequential")]
    [InlineData("blocked-concurrent")]
    [InlineData("cancelled")]
    [InlineData("deadline")]
    [InlineData("dispose-pending")]
    [InlineData("disabled")]
    public async Task ProductionHost_ContainsRealSdkSubscriptionConstruction(string mode)
    {
        var result = await RunAsync(["--self-diagnostics-startup-probe", mode]);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
        Assert.Equal("cold", result.Records[0].GetProperty("phase").GetString());
        Assert.Equal("cleanup", result.Records[^1].GetProperty("phase").GetString());
        Assert.All(result.Records, row => Assert.Equal(result.ProcessId, row.GetProperty("pid").GetInt32()));
        Assert.DoesNotContain(result.Records, row => row.GetProperty("phase").GetString() == "failure");
        var constructed = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "constructed");
        Assert.Equal(0, constructed.GetProperty("commands").GetInt32());
        Assert.Equal(0, constructed.GetProperty("workloadStarts").GetInt32());
        Assert.False(constructed.GetProperty("applicationStarted").GetBoolean());
        var cleanup = result.Records[^1];
        Assert.Equal(0, cleanup.GetProperty("retained").GetInt32());
        Assert.Equal(0, cleanup.GetProperty("contextLeaks").GetInt32());
        Assert.True(cleanup.GetProperty("hostDisposed").GetBoolean());
        Assert.True(cleanup.GetProperty("sourceDisabled").GetBoolean());
        var rejected = mode is "cancelled" or "deadline" or "dispose-pending";
        var outcome = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == (rejected ? "rejected" : "healthy"));
        Assert.Equal(rejected ? 0 : 1, outcome.GetProperty("workloadStarts").GetInt32());
        Assert.Equal(!rejected, outcome.GetProperty("applicationStarted").GetBoolean());
        if (rejected) Assert.Equal(1, outcome.GetProperty("attempts").GetInt32());
        else Assert.True(outcome.GetProperty("httpProbe").GetBoolean());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UnsupportedInvocation_DoesNotStartHost(int variant)
    {
        string[] args = variant switch
        {
            0 => ["--self-diagnostics-startup-probe"],
            1 => ["--self-diagnostics-startup-probe", "unknown"],
            _ => ["--self-diagnostics-startup-probe", "healthy-concurrent", "extra"]
        };
        var result = await RunAsync(args);
        Assert.Equal(64, result.ExitCode);
        Assert.Empty(result.Records);
        Assert.Equal("unsupported self diagnostics startup probe invocation" + Environment.NewLine, result.Error);
    }

    private async Task<ProbeResult> RunAsync(string[] args)
    {
        var start = new ProcessStartInfo(ResolveDotnetHost()) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(SelfDiagnosticsStartupProcessTests).Assembly.Location);
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var processId = process.Id;
        var records = new List<JsonElement>();
        var error = ReadBoundedErrorAsync(process.StandardError);
        try
        {
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
                if (line is null) break;
                Assert.True(line.Length <= 4096 && records.Count < 12, "Probe protocol exceeded bound.");
                using var document = JsonDocument.Parse(line);
                records.Add(document.RootElement.Clone());
                output.WriteLine("SELF-DIAG-STARTUP " + line);
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return new(processId, process.ExitCode, records.ToArray(), await error.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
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
