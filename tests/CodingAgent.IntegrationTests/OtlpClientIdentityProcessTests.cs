using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class OtlpClientIdentityProcessTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> FactoryCases()
    {
        foreach (var mode in new[] { "factory-default", "factory-null-selection" })
            foreach (var protocol in new[] { "TLSv1.2", "TLSv1.3" })
                foreach (var key in new[] { "RSA", "ECDSA" }) yield return [mode, protocol, key];
    }

    public static IEnumerable<object[]> LiveFactoryCases()
    {
        foreach (var mode in new[] { "factory-live-default", "factory-live-null-selection" })
            foreach (var protocol in new[] { "TLSv1.2", "TLSv1.3" })
                foreach (var key in new[] { "RSA", "ECDSA" }) yield return [mode, protocol, key];
    }

    [Theory]
    [MemberData(nameof(LiveFactoryCases))]
    public async Task LiveFactoryRetainsOnlyItsOwnIdentityAcrossAnAnonymousExchange(string mode, string protocol, string key) =>
        AssertIsolated(await RunAsync(["--otlp-client-identity-probe", mode, protocol, key]), mode, protocol, key);

    public static IEnumerable<object[]> ControlCases()
    {
        foreach (var mode in new[] { "collection-control", "anonymous-control" })
            foreach (var protocol in new[] { "TLSv1.2", "TLSv1.3" })
                foreach (var key in new[] { "RSA", "ECDSA" }) yield return [mode, protocol, key];
    }

    [Theory]
    [MemberData(nameof(FactoryCases))]
    public async Task ActualFactoryCannotDonateIdentityToAnUnconfiguredConnection(string mode, string protocol, string key) =>
        AssertIsolated(await RunAsync(["--otlp-client-identity-probe", mode, protocol, key]), mode, protocol, key);

    [Theory]
    [MemberData(nameof(ControlCases))]
    public async Task FreshProcessIdentityObserverControls(string mode, string protocol, string key) =>
        AssertIsolated(await RunAsync(["--otlp-client-identity-probe", mode, protocol, key]), mode, protocol, key);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task UnsupportedInvocationDoesNotPerformTls(int defect)
    {
        string[] args = defect switch
        {
            0 => ["--otlp-client-identity-probe"],
            1 => ["--otlp-client-identity-probe", "unknown", "TLSv1.2", "RSA"],
            2 => ["--otlp-client-identity-probe", "factory-default", "TLSv1.1", "RSA"],
            3 => ["--otlp-client-identity-probe", "factory-default", "TLSv1.2", "DSA"],
            _ => ["--otlp-client-identity-probe", "factory-default", "TLSv1.2", "RSA", "extra"]
        };
        var result = await RunAsync(args);
        Assert.Equal(64, result.ExitCode);
        Assert.Empty(result.Records);
        Assert.Equal("unsupported OTLP client identity probe invocation" + Environment.NewLine, result.Error);
    }

    private static void AssertIsolated(ProbeResult result, string mode, string protocol, string key)
    {
        Assert.Empty(result.Error);
        var cold = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "cold");
        Assert.Equal(0, cold.GetProperty("tlsConnections").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(cold.GetProperty("runtime").GetString()));
        var exchange = Assert.Single(result.Records, row => row.GetProperty("phase").GetString() == "exchange");
        Assert.Equal(mode, exchange.GetProperty("mode").GetString());
        Assert.Equal(protocol, exchange.GetProperty("requestedProtocol").GetString());
        Assert.Equal(key, exchange.GetProperty("key").GetString());
        var identity = exchange.GetProperty("configuredClientIdentity").GetString();
        Assert.Matches("^[0-9A-F]{64}$", identity!);
        var donor = exchange.GetProperty("donor");
        if (mode == "anonymous-control") Assert.Equal(JsonValueKind.Null, donor.ValueKind);
        else
        {
            Assert.Equal(identity, donor.GetProperty("CallbackIdentity").GetString());
            Assert.Equal(identity, donor.GetProperty("RemoteIdentity").GetString());
            Assert.True(donor.GetProperty("RequestReceived").GetBoolean());
        }
        var liveDonor = mode is "factory-live-default" or "factory-live-null-selection";
        Assert.Equal(liveDonor, exchange.GetProperty("keepDonorAlive").GetBoolean());
        var donorAfterProbe = exchange.GetProperty("donorAfterProbe");
        if (liveDonor)
        {
            Assert.Equal(identity, donorAfterProbe.GetProperty("CallbackIdentity").GetString());
            Assert.Equal(identity, donorAfterProbe.GetProperty("RemoteIdentity").GetString());
            Assert.True(donorAfterProbe.GetProperty("RequestReceived").GetBoolean());
            Assert.Equal(1, donorAfterProbe.GetProperty("CallbackCalls").GetInt32());
        }
        else Assert.Equal(JsonValueKind.Null, donorAfterProbe.ValueKind);
        var probe = exchange.GetProperty("probe");
        Assert.True(probe.GetProperty("RequestReceived").GetBoolean());
        Assert.Equal(1, probe.GetProperty("CallbackCalls").GetInt32());
        Assert.Equal(protocol == "TLSv1.2" ? "Tls12" : "Tls13", probe.GetProperty("Protocol").GetString());
        // Do not accept an expected failure/OS skip as a passing security contract.
        Assert.True(exchange.GetProperty("identityAbsent").GetBoolean(),
            "A real OTLP factory must not cause an unconfigured connection to authenticate with any client identity.");
        Assert.False(exchange.GetProperty("inheritedDonorIdentity").GetBoolean());
        Assert.Equal(JsonValueKind.Null, probe.GetProperty("CallbackIdentity").ValueKind);
        Assert.Equal(JsonValueKind.Null, probe.GetProperty("RemoteIdentity").ValueKind);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(3, result.Records.Length);
        Assert.Equal("passed", result.Records[^1].GetProperty("phase").GetString());
    }

    private async Task<ProbeResult> RunAsync(string[] args)
    {
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Path.Combine(
            runtime.Parent?.Parent?.Parent?.FullName ?? throw new InvalidOperationException("Runtime root missing."),
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        Assert.True(Path.IsPathFullyQualified(host) && File.Exists(host));
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add(typeof(OtlpClientIdentityProcessTests).Assembly.Location);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Identity probe did not start.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var stdout = ReadBoundedAsync(process.StandardOutput, deadline.Token);
        var stderr = ReadBoundedAsync(process.StandardError, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var text = await stdout;
            var records = new List<JsonElement>();
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                Assert.True(records.Count < 4);
                using var document = JsonDocument.Parse(line);
                var record = document.RootElement.Clone();
                Assert.Equal(process.Id, record.GetProperty("pid").GetInt32());
                output.WriteLine(line);
                records.Add(record);
            }
            return new(process.ExitCode, records.ToArray(), await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            // Settle both actual readers, including malformed/oversized/timeout failure paths.
            await deadline.CancelAsync();
            try { await Task.WhenAll(stdout, stderr); }
            catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException) { }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (text.Length + count > 8192) throw new InvalidDataException("Identity probe output exceeds bound.");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    private sealed record ProbeResult(int ExitCode, JsonElement[] Records, string Error);
}
