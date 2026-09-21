using System.Net;
using System.Diagnostics;
using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class OtlpNodeHttpHandlerSecurityTests
{
    [Fact]
    public async Task ScratchDirectoryReparseMutationFailsBeforeHelperStartup()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var reviewedNode = RequireReviewedNodePath();
        var reviewedWorker = RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs");
        var directory = Directory.CreateTempSubdirectory("coding-agent-otlp-helper-scratch-");
        var realScratch = Directory.CreateDirectory(Path.Combine(directory.FullName, "real-scratch"));
        var redirectedScratch = Path.Combine(directory.FullName, "redirected-scratch");
        try
        {
            CreateDirectoryJunction(redirectedScratch, realScratch.FullName);
            Assert.True(
                (new DirectoryInfo(redirectedScratch).Attributes & FileAttributes.ReparsePoint) != 0,
                "The test fixture must create a real reparse point.");

            using var handler = new AgentOtlpNodeHttpHandler(
                reviewedNode,
                reviewedWorker,
                redirectedScratch,
                "synthetic-ca"u8.ToArray(),
                "synthetic-certificate"u8.ToArray(),
                "synthetic-private-key"u8.ToArray(),
                TimeSpan.FromSeconds(2));
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://127.0.0.1:9/v1/traces")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent([])
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => invoker.SendAsync(request, CancellationToken.None));

            Assert.Equal("The configured OTLP helper scratch directory is invalid.", exception.Message);
            Assert.DoesNotContain(directory.FullName, exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("synthetic-private-key", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(redirectedScratch))
                Directory.Delete(redirectedScratch, recursive: false);
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PinnedHelperIdentityMismatchFailsBeforeProcessStartupOrNetwork(bool mutateNode)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var reviewedNode = RequireReviewedNodePath();
        var reviewedWorker = RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs");
        var directory = Directory.CreateTempSubdirectory("coding-agent-otlp-helper-identity-");
        try
        {
            var rejectedPath = Path.Combine(
                directory.FullName,
                mutateNode ? "node.exe" : "agent-otlp-node-worker.cjs");
            File.WriteAllBytes(rejectedPath, mutateNode ? [0x7f] : new byte[13_715]);

            using var handler = new AgentOtlpNodeHttpHandler(
                mutateNode ? rejectedPath : reviewedNode,
                mutateNode ? reviewedWorker : rejectedPath,
                directory.FullName,
                "synthetic-ca"u8.ToArray(),
                "synthetic-certificate"u8.ToArray(),
                "synthetic-private-key"u8.ToArray(),
                TimeSpan.FromSeconds(2));
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://127.0.0.1:9/v1/traces")
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent([])
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => invoker.SendAsync(request, CancellationToken.None));

            Assert.Equal(
                "The configured OTLP helper identity did not match the reviewed release.",
                exception.Message);
            Assert.DoesNotContain(directory.FullName, exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("synthetic-private-key", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    private static string RequireReviewedNodePath()
    {
        const string variable = "CODING_AGENT_TEST_WINDOWS_OTLP_NODE_PATH";
        var configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
        {
            throw new InvalidOperationException(
                $"{variable} must identify the reviewed absolute Node executable used by the Windows OTLP tests.");
        }

        var path = Path.GetFullPath(configured);
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new FileNotFoundException(
                $"{variable} must identify an existing regular non-reparse file.",
                path);
        }

        return path;
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(junctionPath);
        start.ArgumentList.Add(targetPath);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to create test junction.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(
            process.ExitCode == 0,
            $"Unable to create test junction (exit={process.ExitCode}; stdout={stdout}; stderr={stderr}).");
    }
}