using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ColdTelemetryProcessTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ColdPublicationBlockPreservesSdkProducerAndPhysicalRetention(int repetition)
    {
        Assert.InRange(repetition, 1, 3);
        var result = await RunAsync(["--cold-telemetry-probe", "blocked-publication"]);
        AssertRecovered(result);
    }

    [Fact]
    public async Task ThrowingPublicationPoisonsOnlyChildAndPreservesPrimitiveAccounting()
    {
        var result = await RunAsync(["--cold-telemetry-probe", "throwing-publication"]);
        AssertPoisoned(result);
    }

    [Fact]
    public async Task FreshReplacementProcessDoesNotInheritPoisonedStaticInitialization()
    {
        var poisoned = await RunAsync(["--cold-telemetry-probe", "throwing-publication"]);
        AssertPoisoned(poisoned);
        var replacement = await RunAsync(["--cold-telemetry-probe", "blocked-publication"]);
        AssertRecovered(replacement);
        Assert.NotEqual(poisoned.ProcessId, replacement.ProcessId);
    }

    [Fact]
    public async Task PrewarmedNegativeControlIsRejectedRatherThanVacuouslyPassing()
    {
        var result = await RunAsync(["--cold-telemetry-probe", "prewarmed-control"]);
        Assert.Equal(65, result.ExitCode);
        Assert.Equal("prewarmed-instruments", Assert.Single(result.Records).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("unexpected")]
    [InlineData(null)]
    public async Task InvalidOrClosedReleaseChannelFailsAfterJoiningOwnedConsumer(string? control)
    {
        var result = await RunAsync(["--cold-telemetry-probe", "blocked-publication"], control);
        Assert.Equal(65, result.ExitCode);
        Assert.Equal(new[] { "cold", "blocked", "cleanup", "failure" }, result.Phases);
        Assert.Equal("release-required", result.Records[^1].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DirectExecutionRejectsUnsupportedInvocation(int shape)
    {
        string[] args = shape switch
        {
            0 => [],
            1 => ["--cold-telemetry-probe", "unknown"],
            _ => ["--cold-telemetry-probe", "blocked-publication", "extra"]
        };
        var result = await RunAsync(args);
        Assert.Equal(64, result.ExitCode);
        Assert.Empty(result.Records);
        Assert.Equal("unsupported cold telemetry probe invocation", result.Error.Trim());
    }

    private static void AssertRecovered(ProbeResult result)
    {
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "cold", "blocked", "settled", "cleanup" }, result.Phases);
        Assert.Equal(0, result.Records[0].GetProperty("coldPublications").GetInt32());
        var blocked = result.Records[1];
        Assert.Equal(128, blocked.GetProperty("sdkEvents").GetInt32());
        Assert.Equal(64, blocked.GetProperty("retainedAtCapacity").GetInt64());
        Assert.Equal(1, blocked.GetProperty("retainedAfterClose").GetInt64());
        Assert.Equal(1, blocked.GetProperty("activeAfterClose").GetInt64());
        Assert.Equal(127, blocked.GetProperty("discardedOrRejected").GetInt64());
        Assert.Equal(2, blocked.GetProperty("independentLogs").GetInt32());
        Assert.True(blocked.GetProperty("completionPending").GetBoolean());
        var settled = result.Records[2];
        Assert.Equal(0, settled.GetProperty("retained").GetInt64());
        Assert.Equal(0, settled.GetProperty("active").GetInt64());
        Assert.Equal(1, settled.GetProperty("delivered").GetInt64());
        Assert.Equal(0, settled.GetProperty("faulted").GetInt64());
        Assert.Equal(127, settled.GetProperty("discardedOrRejected").GetInt64());
        Assert.Equal(1, settled.GetProperty("eventMeasurements").GetInt64());
        Assert.Equal(7, settled.GetProperty("droppedItemMeasurements").GetInt64());
        Assert.False(settled.GetProperty("requiresProcessReplacement").GetBoolean());
        Assert.Empty(result.Error);
    }

    private static void AssertPoisoned(ProbeResult result)
    {
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { "cold", "poisoned", "cleanup" }, result.Phases);
        Assert.Equal(0, result.Records[0].GetProperty("coldPublications").GetInt32());
        var poisoned = result.Records[1];
        Assert.Equal(0, poisoned.GetProperty("retained").GetInt64());
        Assert.Equal(0, poisoned.GetProperty("active").GetInt64());
        Assert.Equal(3, poisoned.GetProperty("faulted").GetInt64());
        Assert.Equal(0, poisoned.GetProperty("delivered").GetInt64());
        Assert.Equal(1, poisoned.GetProperty("publicationAttempts").GetInt32());
        Assert.Equal(2, poisoned.GetProperty("independentLogs").GetInt32());
        Assert.True(poisoned.GetProperty("requiresProcessReplacement").GetBoolean());
        Assert.Empty(result.Error);
    }

    private async Task<ProbeResult> RunAsync(string[] args, string? control = "release")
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
        start.ArgumentList.Add(typeof(ColdTelemetryProcessTests).Assembly.Location);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Probe process did not start.");
        var processId = process.Id;
        var stderr = process.StandardError.ReadToEndAsync();
        var records = new List<JsonElement>();
        try
        {
            while (await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) is { } line)
            {
                Assert.InRange(line.Length, 1, 4096);
                Assert.True(records.Count < 5, "Probe produced unexpected extra records.");
                using var document = JsonDocument.Parse(line);
                var record = document.RootElement.Clone();
                Assert.Equal(processId, record.GetProperty("pid").GetInt32());
                Assert.DoesNotContain("secret", line, StringComparison.Ordinal);
                output.WriteLine($"Cold telemetry child {processId}: {line}");
                records.Add(record);
                if (record.GetProperty("phase").GetString() == "cleanup")
                {
                    Assert.Equal(0, record.GetProperty("retained").GetInt32());
                    Assert.Equal(0, record.GetProperty("active").GetInt32());
                    Assert.True(record.GetProperty("consumerJoined").GetBoolean());
                }
                if (record.GetProperty("phase").GetString() == "blocked")
                {
                    if (control is not null)
                    {
                        await process.StandardInput.WriteLineAsync(control);
                        await process.StandardInput.FlushAsync();
                    }
                    process.StandardInput.Close();
                }
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return new(processId, process.ExitCode, records.ToArray(), await stderr.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            // Only the Process we started is eligible for teardown. Never identify processes by name/PID input.
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private static string ResolveDotnetHost()
    {
        var configured = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (configured is not null)
        {
            Assert.True(Path.IsPathFullyQualified(configured) && File.Exists(configured), "Invalid DOTNET_HOST_PATH.");
            return configured;
        }
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var root = runtime.Parent?.Parent?.Parent?.FullName ?? throw new InvalidOperationException("Runtime root missing.");
        var host = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        Assert.True(File.Exists(host), "Current runtime's dotnet host missing.");
        return host;
    }

    private sealed record ProbeResult(int ProcessId, int ExitCode, JsonElement[] Records, string Error)
    {
        internal string?[] Phases => Records.Select(record => record.GetProperty("phase").GetString()).ToArray();
    }
}
