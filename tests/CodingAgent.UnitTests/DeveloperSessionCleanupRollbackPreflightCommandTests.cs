using CodingAgent.DeveloperSessionCleanupPreflight;

namespace CodingAgent.UnitTests;

public sealed class DeveloperSessionCleanupRollbackPreflightCommandTests
{
    private static readonly DateTimeOffset GeneratedAt =
        new(2026, 8, 22, 13, 0, 0, TimeSpan.Zero);

    public static TheoryData<string[]> InvalidArguments =>
        new()
        {
            { Array.Empty<string>() },
            { new[] { "--workspace-root", "relative-secret-path" } },
            { new[] { "--workspace-root" } },
            { new[] { "--workspace-root", Path.GetPathRoot(Environment.CurrentDirectory)!, "--max-entries", "0" } },
            { new[] { "--workspace-root", Path.GetPathRoot(Environment.CurrentDirectory)!, "--max-entries", "1000001" } },
            { new[] { "--workspace-root", Path.GetPathRoot(Environment.CurrentDirectory)!, "--stability-delay-ms", "-1" } },
            { new[] { "--workspace-root", Path.GetPathRoot(Environment.CurrentDirectory)!, "--stability-delay-ms", "60001" } },
            { new[] { "secret-unknown-argument" } }
        };

    [Fact]
    public async Task Help_DoesNotRequireWorkspaceRoot()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
            ["--help"],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(DeveloperSessionCleanupRollbackPreflightCommand.CleanExitCode, exitCode);
        Assert.Contains("two bounded, read-only", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Exit codes", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public async Task InvalidArguments_ReturnUsageErrorWithoutEchoingInput(string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
            args,
            output,
            error,
            CancellationToken.None);

        Assert.Equal(DeveloperSessionCleanupRollbackPreflightCommand.UsageErrorExitCode, exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.DoesNotContain("relative-secret-path", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-unknown-argument", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DuplicateOption_ReturnsUsageErrorWithoutEchoingWorkspacePath()
    {
        using var temporary = new TemporaryDirectory();
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
            ["--workspace-root", temporary.Root, "--workspace-root", temporary.Root],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(DeveloperSessionCleanupRollbackPreflightCommand.UsageErrorExitCode, exitCode);
        Assert.DoesNotContain(temporary.Root, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedOutput_DoesNotLeakWorkspacePathOrArtifactName(bool json)
    {
        using var temporary = new TemporaryDirectory();
        var secretName = "customer-tenant-session-very-secret.tmp";
        var cleanup = Path.Combine(temporary.Root, "developer-session-cleanup");
        Directory.CreateDirectory(cleanup);
        await File.WriteAllTextAsync(Path.Combine(cleanup, secretName), "opaque-secret-payload");
        var output = new StringWriter();
        var error = new StringWriter();
        var args = new List<string>
        {
            "--workspace-root", temporary.Root,
            "--stability-delay-ms", "0"
        };
        if (json)
            args.Add("--json");

        var exitCode = await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
            args,
            output,
            error,
            CancellationToken.None,
            timeProvider: new FixedTimeProvider(GeneratedAt));

        Assert.Equal(DeveloperSessionCleanupRollbackPreflightCommand.BlockedExitCode, exitCode);
        Assert.Contains("UnknownAdministrativeArtifacts", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(temporary.Root, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretName, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("opaque-secret-payload", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task CleanOutput_DoesNotEchoWorkspacePath()
    {
        using var temporary = new TemporaryDirectory();
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
            ["--workspace-root", temporary.Root, "--stability-delay-ms", "0"],
            output,
            error,
            CancellationToken.None,
            timeProvider: new FixedTimeProvider(GeneratedAt));

        Assert.Equal(DeveloperSessionCleanupRollbackPreflightCommand.CleanExitCode, exitCode);
        Assert.Contains("CLEAN", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(temporary.Root, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task ScanFailure_UsesOnlyFixedFailureCodeAndDoesNotLeakException()
    {
        using var temporary = new TemporaryDirectory();
        var output = new StringWriter();
        var error = new StringWriter();
        const string secretException = "secret storage path and ACL details";

        var exitCode = await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
            ["--workspace-root", temporary.Root, "--json"],
            output,
            error,
            CancellationToken.None,
            static (_, _, _) => throw new DeveloperSessionCleanupRollbackScanException(
                DeveloperSessionCleanupRollbackScanFailureCode.EnumerationFailed,
                new IOException(secretException)),
            new FixedTimeProvider(GeneratedAt));

        Assert.Equal(DeveloperSessionCleanupRollbackPreflightCommand.ScanIncompleteExitCode, exitCode);
        Assert.Contains("EnumerationFailed", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretException, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(temporary.Root, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task UnexpectedFailure_IsFailClosedAndRedacted()
    {
        using var temporary = new TemporaryDirectory();
        var output = new StringWriter();
        var error = new StringWriter();
        const string secretException = "unexpected secret implementation detail";

        var exitCode = await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
            ["--workspace-root", temporary.Root],
            output,
            error,
            CancellationToken.None,
            static (_, _, _) => throw new InvalidOperationException(secretException),
            new FixedTimeProvider(GeneratedAt));

        Assert.Equal(DeveloperSessionCleanupRollbackPreflightCommand.ScanIncompleteExitCode, exitCode);
        Assert.Contains("UnexpectedFailure", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretException, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task Cancellation_ReturnsIncompleteWithoutPartialAuthorization()
    {
        using var temporary = new TemporaryDirectory();
        var output = new StringWriter();
        var error = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exitCode = await DeveloperSessionCleanupRollbackPreflightCommand.RunAsync(
            ["--workspace-root", temporary.Root],
            output,
            error,
            cancellation.Token,
            static (_, _, token) =>
                Task.FromCanceled<DeveloperSessionCleanupRollbackPreflightReport>(token),
            new FixedTimeProvider(GeneratedAt));

        Assert.Equal(DeveloperSessionCleanupRollbackPreflightCommand.ScanIncompleteExitCode, exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Contains("cancelled", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(temporary.Root, error.ToString(), StringComparison.Ordinal);
    }

    private sealed class FixedTimeProvider(DateTimeOffset nowUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => nowUtc;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "coding-agent-cleanup-rollback-preflight-command-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
