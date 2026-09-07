using System.Text;
using CodingAgent.Application.Execution;
using CodingAgent.CommandCapture;

namespace CodingAgent.UnitTests;

public sealed class CommandCaptureTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-command-capture-tests",
        Guid.NewGuid().ToString("N"));

    public CommandCaptureTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void LogicalCommandHash_IsLengthDelimitedAndDeterministic()
    {
        var first = CommandCaptureContract.ComputeLogicalCommandSha256("dotnet", ["ab", "c"]);
        var replay = CommandCaptureContract.ComputeLogicalCommandSha256("dotnet", ["ab", "c"]);
        var differentBoundary = CommandCaptureContract.ComputeLogicalCommandSha256("dotnet", ["a", "bc"]);

        Assert.Equal(first, replay);
        Assert.NotEqual(first, differentBoundary);
        Assert.True(CommandCaptureContract.IsLowerSha256(first));
    }

    [Fact]
    public async Task ReadManifest_EmitsOnlyTheBoundedFinalManifest()
    {
        var artifact = CreateArtifactDirectory();
        const string json = "{\"schema\":\"codingagent-command-capture/v1\"}";
        await File.WriteAllTextAsync(
            Path.Combine(artifact, CommandCaptureContract.ManifestFileName),
            json,
            new UTF8Encoding(false));
        await using var output = new MemoryStream();
        using var error = new StringWriter();

        var exitCode = await CommandCaptureCommand.RunAsync(
            ["read-manifest"],
            output,
            error,
            CancellationToken.None,
            artifact);

        Assert.Equal(0, exitCode);
        Assert.Equal(json, Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task ReadStream_RejectsContentBeyondTheCallerBoundWithoutEchoingIt()
    {
        var artifact = CreateArtifactDirectory();
        await File.WriteAllTextAsync(
            Path.Combine(artifact, CommandCaptureContract.StandardOutputFileName),
            "sensitive",
            new UTF8Encoding(false));
        await using var output = new MemoryStream();
        using var error = new StringWriter();

        var exitCode = await CommandCaptureCommand.RunAsync(
            ["read-stream", "stdout", "4"],
            output,
            error,
            CancellationToken.None,
            artifact);

        Assert.Equal(200, exitCode);
        Assert.Empty(output.ToArray());
        Assert.DoesNotContain("sensitive", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadManifest_RejectsSymlinkOrOversizedEvidence()
    {
        var artifact = CreateArtifactDirectory();
        await File.WriteAllBytesAsync(
            Path.Combine(artifact, CommandCaptureContract.ManifestFileName),
            new byte[CommandCaptureContract.MaximumManifestUtf8Bytes + 1]);
        await using var output = new MemoryStream();
        using var error = new StringWriter();

        var exitCode = await CommandCaptureCommand.RunAsync(
            ["read-manifest"],
            output,
            error,
            CancellationToken.None,
            artifact);

        Assert.Equal(200, exitCode);
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public async Task SandboxProbe_InvalidArgumentsFailClosedWithoutOutput()
    {
        await using var output = new MemoryStream();
        using var error = new StringWriter();

        var exitCode = await CommandCaptureCommand.RunAsync(
            ["sandbox-probe", "1654"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(CommandCaptureContract.CaptureFailureExitCode, exitCode);
        Assert.Empty(output.ToArray());
        Assert.Contains("ArgumentException", error.ToString(), StringComparison.Ordinal);
    }

    private string CreateArtifactDirectory()
    {
        var artifact = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(artifact);
        return artifact;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
