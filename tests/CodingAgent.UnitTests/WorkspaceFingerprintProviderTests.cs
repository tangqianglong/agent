using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class WorkspaceFingerprintProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-fingerprint-tests",
        Guid.NewGuid().ToString("N"));

    public WorkspaceFingerprintProviderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ComputeAsync_ExcludesBinAndObjContent()
    {
        await WriteAsync("src/Agent.cs", "public sealed class Agent { }");
        await WriteAsync("bin/Release/net10.0/Agent.dll", "generated-v1");
        await WriteAsync("obj/project.assets.json", "assets-v1");
        var sut = new WorkspaceFingerprintProvider();

        var before = await sut.ComputeAsync(_root, CancellationToken.None);
        await WriteAsync("bin/Release/net10.0/Agent.dll", "generated-v2");
        await WriteAsync("bin/Debug/net10.0/new.cache", "new generated output");
        await WriteAsync("obj/project.assets.json", "assets-v2");
        await WriteAsync("obj/Debug/net10.0/Agent.g.cs", "generated source");
        var after = await sut.ComputeAsync(_root, CancellationToken.None);

        Assert.Equal(before, after);
    }

    [Fact]
    public async Task ComputeAsync_SourceContentChange_ChangesFingerprint()
    {
        await WriteAsync("src/Agent.cs", "public sealed class Agent { }");
        await WriteAsync("Agent.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var sut = new WorkspaceFingerprintProvider();

        var first = await sut.ComputeAsync(_root, CancellationToken.None);
        var unchanged = await sut.ComputeAsync(_root, CancellationToken.None);
        await WriteAsync("src/Agent.cs", "public sealed class Agent { public int Version => 2; }");
        var changed = await sut.ComputeAsync(_root, CancellationToken.None);

        Assert.Equal(first, unchanged);
        Assert.NotEqual(first, changed);
        Assert.Matches("^[0-9a-f]{64}$", changed);
    }

    [Fact]
    public async Task ComputeAsync_ReparsePointRoot_IsRejectedWhenSupportedOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var target = Path.Combine(_root, "target");
        var link = Path.Combine(_root, "workspace-link");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, "Agent.cs"), "public sealed class Agent { }");

        try
        {
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                // Windows may have symbolic-link creation disabled by policy or Developer Mode.
                return;
            }

            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            var sut = new WorkspaceFingerprintProvider();

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sut.ComputeAsync(link, CancellationToken.None));

            Assert.Contains("reparse point", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    private async Task WriteAsync(string relativePath, string content)
    {
        var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
