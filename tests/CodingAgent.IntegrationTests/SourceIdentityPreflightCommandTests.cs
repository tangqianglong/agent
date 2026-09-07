using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Domain.Models;
using CodingAgent.SourceIdentityPreflight;

namespace CodingAgent.IntegrationTests;

public sealed class SourceIdentityPreflightCommandTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-source-preflight", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FilePreflight_BlocksLegacyNonTerminalJobWithoutLeakingIdentity()
    {
        Directory.CreateDirectory(_root);
        const string sensitiveIdentity = "tenant/private-repository-42";
        await WriteSnapshotAsync(new AgentRunJob
        {
            JobId = Guid.NewGuid(),
            Status = AgentJobStatus.AwaitingApproval,
            Request = new AgentRunRequest
            {
                ProjectPath = "/workspace/repo",
                SourceIdentity = sensitiveIdentity
            },
            Result = new AgentRunResult { Approval = new ApprovalCheckpoint() }
        });
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await SourceIdentityPreflightCommand.RunAsync(
            ["--provider", "file", "--path", _root, "--json"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(SourceIdentityPreflightCommand.IncompatibleExitCode, exitCode);
        Assert.Contains("InvalidCheckpointSourceIdentity", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sensitiveIdentity, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task FilePreflight_ReturnsReadyForCompatibleJobsAndBlocksInvalidJson()
    {
        Directory.CreateDirectory(_root);
        await WriteSnapshotAsync(new AgentRunJob
        {
            JobId = Guid.NewGuid(),
            Status = AgentJobStatus.Queued,
            Request = new AgentRunRequest
            {
                ProjectPath = "/workspace/repo",
                SourceIdentity = "tenant/storage/repository-42"
            }
        });

        using var readyOutput = new StringWriter();
        var readyCode = await SourceIdentityPreflightCommand.RunAsync(
            ["--provider", "file", "--path", _root],
            readyOutput,
            TextWriter.Null,
            CancellationToken.None);

        await File.WriteAllTextAsync(Path.Combine(_root, "broken.json"), "{not-json");
        using var blockedOutput = new StringWriter();
        var blockedCode = await SourceIdentityPreflightCommand.RunAsync(
            ["--provider", "file", "--path", _root],
            blockedOutput,
            TextWriter.Null,
            CancellationToken.None);

        Assert.Equal(SourceIdentityPreflightCommand.CompatibleExitCode, readyCode);
        Assert.Contains("READY", readyOutput.ToString(), StringComparison.Ordinal);
        Assert.Equal(SourceIdentityPreflightCommand.IncompatibleExitCode, blockedCode);
        Assert.Contains("InvalidPersistedSnapshot", blockedOutput.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preflight_RejectsAmbiguousOrProviderSpecificArguments()
    {
        string[][] invalidArguments =
        [
            ["--provider", "1"],
            ["--provider", "file", "--provider", "sqlserver"],
            ["--provider", "sqlserver", "--path", _root],
            ["--provider", "file", "--connection-string-env", "CODING_AGENT_SQL_PREFLIGHT_CONNECTION"],
            ["--provider", "file", "--timeout-seconds", "30"],
            ["--provider", "sqlserver", "--connection-string-env", "NOT-PORTABLE"],
            ["--json"]
        ];

        foreach (var arguments in invalidArguments)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exitCode = await SourceIdentityPreflightCommand.RunAsync(
                arguments,
                output,
                error,
                CancellationToken.None);

            Assert.Equal(SourceIdentityPreflightCommand.UsageErrorExitCode, exitCode);
            Assert.Equal(string.Empty, output.ToString());
            Assert.Contains("Usage:", error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Preflight_HelpDoesNotRequireAProvider()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await SourceIdentityPreflightCommand.RunAsync(
            ["--help"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(SourceIdentityPreflightCommand.CompatibleExitCode, exitCode);
        Assert.Contains("Exit codes:", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    private async Task WriteSnapshotAsync(AgentRunJob job)
    {
        var snapshot = new { job, events = Array.Empty<AgentJobEvent>() };
        await File.WriteAllTextAsync(
            Path.Combine(_root, $"{job.JobId:N}.json"),
            JsonSerializer.Serialize(snapshot, JsonOptions));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
