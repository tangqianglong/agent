using System.Security.Cryptography;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

internal static class WindowsOtlpTestTransport
{
    private const string NodePathEnvironmentVariable = "CODING_AGENT_TEST_WINDOWS_OTLP_NODE_PATH";
    private const string ExpectedNodeSha256 = "5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5";
    private const string ExpectedWorkerSha256 = "057a49546424fbffe1b05f4f79fb531d63e112739b02edce25ab287c6df3a4e4";
    private const long ExpectedNodeLength = 93_381_448;
    private const long ExpectedWorkerLength = 15_161;

    private static readonly Lazy<ReviewedBundle> ReviewedBundleInstance =
        new(LoadReviewedBundle, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static void Configure(AgentOtlpExporterOptions options, string scratchPath)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!OperatingSystem.IsWindows())
            return;

        var bundle = ReviewedBundleInstance.Value;
        var scratchDirectory = RequireScratchDirectory(scratchPath);
        options.WindowsTlsHelperNodePath = bundle.NodePath;
        options.WindowsTlsHelperScriptPath = bundle.WorkerPath;
        options.WindowsTlsHelperScratchPath = scratchDirectory;
    }

    internal static void Configure(IDictionary<string, string?> settings, string scratchPath)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!OperatingSystem.IsWindows())
            return;

        var bundle = ReviewedBundleInstance.Value;
        var scratchDirectory = RequireScratchDirectory(scratchPath);
        settings["OpenTelemetry:Otlp:WindowsTlsHelperNodePath"] = bundle.NodePath;
        settings["OpenTelemetry:Otlp:WindowsTlsHelperScriptPath"] = bundle.WorkerPath;
        settings["OpenTelemetry:Otlp:WindowsTlsHelperScratchPath"] = scratchDirectory;
    }

    private static ReviewedBundle LoadReviewedBundle()
    {
        var configuredNodePath = Environment.GetEnvironmentVariable(NodePathEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(configuredNodePath) ||
            !Path.IsPathFullyQualified(configuredNodePath))
        {
            throw new InvalidOperationException(
                $"{NodePathEnvironmentVariable} must identify the reviewed absolute Node executable used by the Windows OTLP tests.");
        }

        var nodePath = RequirePinnedFile(
            configuredNodePath,
            "node.exe",
            ExpectedNodeLength,
            ExpectedNodeSha256,
            NodePathEnvironmentVariable);
        var workerPath = RequirePinnedFile(
            RepositoryTestPaths.GetRepositoryFile(
                "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs"),
            "agent-otlp-node-worker.cjs",
            ExpectedWorkerLength,
            ExpectedWorkerSha256,
            "the repository OTLP worker");
        return new ReviewedBundle(nodePath, workerPath);
    }

    private static string RequirePinnedFile(
        string configuredPath,
        string expectedFileName,
        long expectedLength,
        string expectedSha256,
        string description)
    {
        var path = Path.GetFullPath(configuredPath);
        var file = new FileInfo(path);
        file.Refresh();
        if (!file.Exists ||
            (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            !string.Equals(file.Name, expectedFileName, StringComparison.OrdinalIgnoreCase) ||
            file.Length != expectedLength)
        {
            throw new FileNotFoundException(
                $"{description} must identify the reviewed regular non-reparse file identity.",
                path);
        }

        string actualSha256;
        using (var stream = new FileStream(
                   path,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.Read,
                   bufferSize: 128 * 1024,
                   FileOptions.SequentialScan))
        {
            actualSha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        file.Refresh();
        if (!file.Exists ||
            (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            file.Length != expectedLength ||
            !string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{description} did not match the reviewed file identity.");
        }

        return path;
    }

    private static string RequireScratchDirectory(string configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath) ||
            !Path.IsPathFullyQualified(configuredPath))
        {
            throw new InvalidOperationException(
                "The Windows OTLP test helper scratch path must be an existing absolute directory.");
        }

        var path = Path.GetFullPath(configuredPath);
        var directory = new DirectoryInfo(path);
        directory.Refresh();
        if (!directory.Exists ||
            (directory.Attributes & FileAttributes.Directory) == 0 ||
            (directory.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new DirectoryNotFoundException(
                "The Windows OTLP test helper scratch path must be an existing non-reparse directory.");
        }

        return path;
    }

    private sealed record ReviewedBundle(string NodePath, string WorkerPath);
}
