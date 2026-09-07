using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class HostExecutableIdentityProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-host-executable-tests",
        Guid.NewGuid().ToString("N"));

    public HostExecutableIdentityProviderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ResolveAndVerify_ConfiguredExecutableReturnsContentAddressedIdentity()
    {
        var path = CreateExecutable(_root, "git", "reviewed-git-binary");
        var provider = ConfiguredProvider(path);

        var identity = provider.ResolveAndVerify("git");

        Assert.Equal("git", identity.ExecutableName);
        Assert.True(string.Equals(path, identity.Path, PathComparison()));
        Assert.Equal(HashPath(path), identity.PathSha256);
        Assert.Equal(HashText("reviewed-git-binary"), identity.ContentSha256);
        Assert.Equal(Encoding.UTF8.GetByteCount("reviewed-git-binary"), identity.Length);
    }

    [Fact]
    public void Constructor_RejectsRelativeOrMismatchedConfiguredPathsWithoutLeakingThem()
    {
        const string relativePath = "private/path/git";
        var relative = new AgentExecutionOptions
        {
            HostExecutablePaths = new Dictionary<string, string> { ["git"] = relativePath }
        };
        var mismatched = new AgentExecutionOptions
        {
            HostExecutablePaths = new Dictionary<string, string>
            {
                ["git"] = Path.Combine(_root, ExecutableFileName("not-git"))
            }
        };

        var relativeError = Assert.Throws<InvalidOperationException>(() =>
            new HostExecutableIdentityProvider(relative));
        var mismatchError = Assert.Throws<InvalidOperationException>(() =>
            new HostExecutableIdentityProvider(mismatched));

        Assert.DoesNotContain(relativePath, relativeError.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(_root, mismatchError.ToString(), PathComparison());
    }

    [Fact]
    public void ResolveAndVerify_RejectsDirectoryAndDoesNotExposeAbsolutePath()
    {
        var directory = Path.Combine(_root, ExecutableFileName("git"));
        Directory.CreateDirectory(directory);
        var provider = ConfiguredProvider(directory);

        var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify("git"));

        Assert.Contains("'git'", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(directory, error.ToString(), PathComparison());
    }

    [Fact]
    public void ResolveAndVerify_RejectsExecutableFileReparsePointWhenSupported()
    {
        var targetDirectory = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var target = CreateExecutable(targetDirectory, "git-target", "reviewed-git-binary");
        var link = Path.Combine(_root, ExecutableFileName("git"));
        if (!FileSecurityTestHelpers.TryCreateFileSymbolicLink(link, target))
            return;

        var provider = ConfiguredProvider(link);
        var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify("git"));

        Assert.DoesNotContain(link, error.ToString(), PathComparison());
    }

    [Fact]
    public void ResolveAndVerify_RejectsReparsePointInParentPathWhenSupported()
    {
        var targetDirectory = Directory.CreateDirectory(Path.Combine(_root, "real-bin")).FullName;
        CreateExecutable(targetDirectory, "git", "reviewed-git-binary");
        var linkedDirectory = Path.Combine(_root, "linked-bin");
        if (!FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(linkedDirectory, targetDirectory))
            return;

        try
        {
            var linkedExecutable = Path.Combine(linkedDirectory, ExecutableFileName("git"));
            var provider = ConfiguredProvider(linkedExecutable);

            var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify("git"));

            Assert.DoesNotContain(linkedExecutable, error.ToString(), PathComparison());
        }
        finally
        {
            FileSecurityTestHelpers.DeleteDirectoryLinkIfPresent(linkedDirectory);
        }
    }

    [Fact]
    public void ResolveAndVerify_ContentDriftAfterInitialResolutionFailsClosed()
    {
        var path = CreateExecutable(_root, "git", "reviewed-content-a");
        var provider = ConfiguredProvider(path);
        var initial = provider.ResolveAndVerify("git");

        File.WriteAllText(path, "reviewed-content-b", new UTF8Encoding(false));

        var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify("git"));
        Assert.Equal(HashText("reviewed-content-a"), initial.ContentSha256);
        Assert.DoesNotContain(path, error.ToString(), PathComparison());
    }

    [Fact]
    public void ResolveAndVerify_PathChangeAfterInitialResolutionDoesNotRetargetCachedIdentity()
    {
        var firstDirectory = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        var secondDirectory = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var firstPath = CreateExecutable(firstDirectory, "git", "same-reviewed-content");
        CreateExecutable(secondDirectory, "git", "same-reviewed-content");
        var pathValue = firstDirectory;
        var provider = new HostExecutableIdentityProvider(
            new AgentExecutionOptions(),
            () => pathValue);

        var first = provider.ResolveAndVerify("git");
        pathValue = secondDirectory;
        var second = provider.ResolveAndVerify("git");

        Assert.True(string.Equals(firstPath, first.Path, PathComparison()));
        Assert.Equal(first, second);
    }

    [Fact]
    public void ResolveAndVerify_IgnoresRelativePathEntriesAndNeverSearchesWorkingDirectory()
    {
        CreateExecutable(_root, "git", "unreviewed-working-directory-binary");
        var provider = new HostExecutableIdentityProvider(
            new AgentExecutionOptions(),
            () => ".");

        var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify("git"));

        Assert.DoesNotContain(_root, error.ToString(), PathComparison());
    }

    [Fact]
    public void ResolveAndVerify_MissingConfiguredExecutableDoesNotExposeAbsolutePath()
    {
        var path = Path.Combine(_root, ExecutableFileName("git"));
        var provider = ConfiguredProvider(path);

        var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify("git"));

        Assert.Equal("Host executable identity verification failed for 'git'.", error.Message);
        Assert.DoesNotContain(path, error.ToString(), PathComparison());
    }

    [Fact]
    public void ResolveAndVerify_UnixExecutableWithoutExecutePermissionFailsClosed()
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = CreateExecutable(_root, "git", "reviewed-git-binary");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var provider = ConfiguredProvider(path);

        var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify("git"));

        Assert.DoesNotContain(path, error.ToString(), StringComparison.Ordinal);
    }

    private static HostExecutableIdentityProvider ConfiguredProvider(string path) => new(
        new AgentExecutionOptions
        {
            HostExecutablePaths = new Dictionary<string, string> { ["git"] = path }
        });

    private static string CreateExecutable(string directory, string name, string content)
    {
        var path = Path.GetFullPath(Path.Combine(directory, ExecutableFileName(name)));
        File.WriteAllText(path, content, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        return path;
    }

    private static string ExecutableFileName(string name) =>
        OperatingSystem.IsWindows() ? name + ".exe" : name;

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

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
