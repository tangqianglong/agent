using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed class ProjectPathValidatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-tests", Guid.NewGuid().ToString("N"));

    public ProjectPathValidatorTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ValidateAndNormalize_AllowsConfiguredRoot()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var sut = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        Assert.Equal(Path.GetFullPath(project), sut.ValidateAndNormalize(project));
    }

    [Fact]
    public void ValidateAndNormalize_RejectsOutsideRoot()
    {
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "coding-agent-outside", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var sut = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
            Assert.Throws<UnauthorizedAccessException>(() => sut.ValidateAndNormalize(outside));
        }
        finally { Directory.Delete(outside, true); }
    }

    [Fact]
    public void PathContainment_RejectsDifferentWindowsVolumes()
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.False(SafePathGuard.IsContained(@"D:\candidate", @"C:\allowed"));
        Assert.False(SafePathGuard.IsContained(@"C:\allowed", @"D:\candidate"));
    }

    [Fact]
    public void ResolveContainedPath_RejectsTraversal()
    {
        var sut = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        Assert.Throws<UnauthorizedAccessException>(() => sut.ResolveContainedPath(_root, "../secret.txt"));
    }

    [Fact]
    public void ResolveContainedPath_RejectsSymbolicLinkTarget()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "linked-project")).FullName;
        var outside = Path.Combine(Path.GetTempPath(), "coding-agent-linked-secret-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(outside, "secret");
        var link = Path.Combine(project, "secret.txt");
        try
        {
            try { File.CreateSymbolicLink(link, outside); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return;
            }

            var sut = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
            Assert.Throws<UnauthorizedAccessException>(() => sut.ResolveContainedPath(project, "secret.txt"));
        }
        finally
        {
            if (File.Exists(link)) File.Delete(link);
            if (File.Exists(outside)) File.Delete(outside);
        }
    }
    [Fact]
    public void ResolveContainedPath_RejectsDirectoryJunction()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "junction-project")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "junction-target")).FullName;
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        var link = Path.Combine(project, "linked-directory");
        if (!FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(link, outside)) return;

        try
        {
            var sut = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
            Assert.Throws<UnauthorizedAccessException>(() =>
                sut.ResolveContainedPath(project, "linked-directory/secret.txt"));
        }
        finally
        {
            FileSecurityTestHelpers.DeleteDirectoryLinkIfPresent(link);
        }
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}



