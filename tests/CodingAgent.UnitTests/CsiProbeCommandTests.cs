using CodingAgent.CsiProbe;

namespace CodingAgent.UnitTests;

public sealed class CsiProbeCommandTests
{
    private const string AttemptId = "00000000-0000-4000-8000-000000000001";

    [Theory]
    [InlineData("write", "Write", 60)]
    [InlineData("read", "Read", 3600)]
    public void Parse_accepts_the_exact_reviewed_protocol_without_touching_the_runtime_filesystem(
        string mode,
        string expectedMode,
        int holdSeconds)
    {
        CsiProbeCommand.ProbeOptions options = CsiProbeCommand.Parse(
        [
            mode,
            "--workspace", "/workspace",
            "--attempt-id", AttemptId,
            "--hold-seconds", holdSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ]);

        Assert.Equal(expectedMode, options.Mode.ToString());
        Assert.Equal("/workspace", options.Workspace);
        Assert.Equal(Guid.Parse(AttemptId), options.AttemptId);
        Assert.Equal(holdSeconds, options.HoldSeconds);
    }

    [Theory]
    [InlineData("WRITE", "--workspace", "/workspace", "--attempt-id", AttemptId, "--hold-seconds", "60")]
    [InlineData("write", "--attempt-id", AttemptId, "--workspace", "/workspace", "--hold-seconds", "60")]
    [InlineData("write", "--workspace", "/tmp", "--attempt-id", AttemptId, "--hold-seconds", "60")]
    [InlineData("write", "--workspace", "/workspace", "--attempt-id", "00000000-0000-0000-0000-000000000000", "--hold-seconds", "60")]
    [InlineData("write", "--workspace", "/workspace", "--attempt-id", AttemptId, "--hold-seconds", "59")]
    [InlineData("write", "--workspace", "/workspace", "--attempt-id", AttemptId, "--hold-seconds", "3601")]
    public void Parse_rejects_any_protocol_drift(params string[] arguments)
    {
        Assert.Throws<ArgumentException>(() => CsiProbeCommand.Parse(arguments));
    }

    [Fact]
    public async Task RunAsync_reports_bounded_failure_for_invalid_arguments()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await CsiProbeCommand.RunAsync([], output, error, CancellationToken.None);

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.StartsWith("CSI probe failed: Usage:", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Environment.NewLine + "   at ", error.ToString(), StringComparison.Ordinal);
    }
}
