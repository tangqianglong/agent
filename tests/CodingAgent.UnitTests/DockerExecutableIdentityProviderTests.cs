using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DockerExecutableIdentityProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-docker-executable-tests",
        Guid.NewGuid().ToString("N"));

    public DockerExecutableIdentityProviderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ResolveAndVerify_ConfiguredExecutableReturnsContentAddressedIdentity()
    {
        var path = CreateExecutable(_root, "reviewed-docker-binary");
        var provider = ConfiguredProvider(path);

        var identity = provider.ResolveAndVerify();

        Assert.Equal("docker", identity.ExecutableName);
        Assert.True(string.Equals(path, identity.Path, PathComparison()));
        Assert.Equal(HashPath(path), identity.PathSha256);
        Assert.Equal(HashText("reviewed-docker-binary"), identity.ContentSha256);
        Assert.Equal(Encoding.UTF8.GetByteCount("reviewed-docker-binary"), identity.Length);
    }

    [Fact]
    public void ResolveAndVerify_SameLengthContentDriftAfterInitialResolutionFailsClosed()
    {
        var path = CreateExecutable(_root, "reviewed-content-a");
        var provider = ConfiguredProvider(path);
        var initial = provider.ResolveAndVerify();

        File.WriteAllText(path, "reviewed-content-b", new UTF8Encoding(false));

        var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);
        Assert.Equal(HashText("reviewed-content-a"), initial.ContentSha256);
        AssertDoesNotLeak(path, initial.ContentSha256, error);
    }

    [Fact]
    public void ResolveAndVerify_LengthDriftAfterInitialResolutionFailsClosed()
    {
        var path = CreateExecutable(_root, "reviewed-content");
        var provider = ConfiguredProvider(path);
        var initial = provider.ResolveAndVerify();

        File.AppendAllText(path, "-changed", new UTF8Encoding(false));

        var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);
        AssertDoesNotLeak(path, initial.ContentSha256, error);
    }

    [Fact]
    public void ResolveAndVerify_MissingExecutableDoesNotExposeAbsolutePath()
    {
        var path = Path.Combine(_root, ExecutableFileName());
        var provider = ConfiguredProvider(path);

        var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);

        Assert.Equal("Docker executable identity verification failed.", error.Message);
        AssertDoesNotLeak(path, null, error);
    }

    [Fact]
    public void ResolveAndVerify_RejectsDirectoryAndDoesNotExposeAbsolutePath()
    {
        var directory = Path.Combine(_root, ExecutableFileName());
        Directory.CreateDirectory(directory);
        var provider = ConfiguredProvider(directory);

        var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);

        AssertDoesNotLeak(directory, null, error);
    }

    [Fact]
    public void ResolveAndVerify_RejectsExecutableFileReparsePointWhenSupported()
    {
        var targetDirectory = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var target = CreateExecutable(targetDirectory, "reviewed-docker-binary");
        var link = Path.Combine(_root, ExecutableFileName());
        if (!FileSecurityTestHelpers.TryCreateFileSymbolicLink(link, target))
            return;

        var provider = ConfiguredProvider(link);
        var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);

        AssertDoesNotLeak(link, null, error);
    }

    [Fact]
    public void ResolveAndVerify_RejectsReparsePointInParentPathWhenSupported()
    {
        var targetDirectory = Directory.CreateDirectory(Path.Combine(_root, "real-bin")).FullName;
        CreateExecutable(targetDirectory, "reviewed-docker-binary");
        var linkedDirectory = Path.Combine(_root, "linked-bin");
        if (!FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(linkedDirectory, targetDirectory))
            return;

        try
        {
            var linkedExecutable = Path.Combine(linkedDirectory, ExecutableFileName());
            var provider = ConfiguredProvider(linkedExecutable);

            var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);

            AssertDoesNotLeak(linkedExecutable, null, error);
        }
        finally
        {
            FileSecurityTestHelpers.DeleteDirectoryLinkIfPresent(linkedDirectory);
        }
    }

    [Fact]
    public void ResolveAndVerify_UnixExecutePermissionDriftFailsClosed()
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = CreateExecutable(_root, "reviewed-docker-binary");
        var provider = ConfiguredProvider(path);
        var initial = provider.ResolveAndVerify();
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);

        AssertDoesNotLeak(path, initial.ContentSha256, error);
    }

    [Fact]
    public void ResolveAndVerify_RejectsOversizedExecutableWithoutReadingOrLeakingIt()
    {
        var path = Path.GetFullPath(Path.Combine(_root, ExecutableFileName()));
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.SetLength(DockerExecutableIdentityProvider.MaximumExecutableLengthBytes + 1);
        EnsureExecutable(path);
        var provider = ConfiguredProvider(path);

        var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);

        AssertDoesNotLeak(path, null, error);
    }

    [Fact]
    public void ResolveAndVerify_InvalidConfiguredPathDoesNotExposeRawValue()
    {
        const string rawPath = "private/docker";
        var provider = ConfiguredProvider(rawPath);

        var error = Assert.Throws<InvalidOperationException>(provider.ResolveAndVerify);

        Assert.DoesNotContain(rawPath, error.ToString(), StringComparison.Ordinal);
    }

    private static DockerExecutableIdentityProvider ConfiguredProvider(string path) => new(
        new AgentExecutionOptions { DockerExecutable = path });

    private static string CreateExecutable(string directory, string content)
    {
        var path = Path.GetFullPath(Path.Combine(directory, ExecutableFileName()));
        File.WriteAllText(path, content, new UTF8Encoding(false));
        EnsureExecutable(path);
        return path;
    }

    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static string ExecutableFileName() => OperatingSystem.IsWindows() ? "docker.exe" : "docker";

    private static string HashText(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string HashPath(string path)
    {
        var value = OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path;
        return HashText(value);
    }

    private static StringComparison PathComparison() => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static void AssertDoesNotLeak(string path, string? digest, Exception error)
    {
        Assert.DoesNotContain(path, error.ToString(), PathComparison());
        if (digest is not null)
            Assert.DoesNotContain(digest, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
