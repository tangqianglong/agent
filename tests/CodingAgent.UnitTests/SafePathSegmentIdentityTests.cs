using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class SafePathSegmentIdentityTests : IDisposable
{
    private static readonly string[] Names = [" leading", "\u00a0leading", "\u2003leading", "trailing\u00a0", "trailing\u2003", "\u00a0"];
    private readonly string _container = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "path-segment651-" + Guid.NewGuid().ToString("N")));
    private readonly List<string> _directories = [];
    private readonly List<string> _files = [];
    private readonly List<string> _links = [];
    private readonly string _project;
    private readonly ProjectPathValidator _validator;
    private readonly FileTool _tool;

    public SafePathSegmentIdentityTests()
    {
        Assert.Equal(Path.GetFileName(_container), Path.GetRelativePath(Path.GetFullPath(Path.GetTempPath()), _container));
        Assert.False(Directory.Exists(_container));
        Assert.False(File.Exists(_container));
        AddDirectory(_container);
        _project = Path.Combine(_container, "project");
        AddDirectory(_project);
        _validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_container] });
        var options = new AgentOptions();
        _tool = new FileTool(_validator, new ProjectIndexer(options), options);
    }

    public static IEnumerable<object[]> ExistingPaths()
    {
        foreach (var name in Names)
            foreach (var shape in new[] { "directory", "leaf", "nested" }) yield return [name, shape];
    }

    public static IEnumerable<object[]> MissingPaths()
    {
        foreach (var name in Names.Where(name => name.Trim().Length > 0))
            foreach (var shape in new[] { "directory", "leaf" }) yield return [name, shape];
    }

    public static IEnumerable<object[]> WhitespaceNames() => Names.Select(name => new object[] { name });
    public static IEnumerable<object[]> ReadableFileNames() => Names.Where(name => name.Trim().Length > 0).Select(name => new object[] { name });
    public static IEnumerable<object[]> LinkedNames()
    {
        foreach (var name in Names)
            foreach (var outsideProject in new[] { false, true }) yield return [name, outsideProject];
    }

    [Theory]
    [MemberData(nameof(ExistingPaths))]
    public void ExistingExactSegmentsAreNotRewritten(string name, string shape)
    {
        var parent = _project;
        if (shape != "leaf")
        {
            parent = Path.Combine(parent, name);
            AddDirectory(parent);
        }
        if (shape == "nested")
        {
            parent = Path.Combine(parent, name);
            AddDirectory(parent);
        }
        var target = Path.Combine(parent, shape == "leaf" ? name : "Value.cs");
        AddFile(target, "exact file");

        SafePathGuard.EnsureContainedPath(_project, target, targetMustExist: true);
        Assert.Equal(target, _validator.ResolveContainedPath(_project, Path.Combine(".", Path.GetRelativePath(_project, target))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\u00a0")]
    public void EntirelyWhitespaceRequestsRemainRejected(string? relative)
    {
        Assert.ThrowsAny<ArgumentException>(() => _validator.ResolveContainedPath(_project, relative!));
    }

    [Theory]
    [MemberData(nameof(MissingPaths))]
    public void TrimmedDecoyCannotProveMissingExactTargetExists(string name, string shape)
    {
        string target;
        if (shape == "leaf")
        {
            AddFile(Path.Combine(_project, name.Trim()), "decoy");
            target = Path.Combine(_project, name);
        }
        else
        {
            var decoy = Path.Combine(_project, name.Trim());
            AddDirectory(decoy);
            AddFile(Path.Combine(decoy, "Value.cs"), "decoy");
            target = Path.Combine(_project, name, "Value.cs");
        }
        Assert.False(File.Exists(target));

        Assert.Throws<IOException>(() => SafePathGuard.EnsureContainedPath(_project, target, targetMustExist: true));
    }

    [Theory]
    [MemberData(nameof(WhitespaceNames))]
    public void NonDirectoryAncestorCannotBeHiddenByTrimmedDecoy(string name)
    {
        AddFile(Path.Combine(_project, name), "not a directory");
        AddTrimmedDecoy(name);
        var target = Path.Combine(_project, name, "Value.cs");

        Assert.Throws<IOException>(() => SafePathGuard.EnsureContainedPath(_project, target, targetMustExist: false));
        Assert.Throws<IOException>(() => _validator.ResolveContainedPath(_project, Path.GetRelativePath(_project, target)));
    }

    [Theory]
    [MemberData(nameof(LinkedNames))]
    public void PublicResolverRejectsExactWhitespaceNamedDirectoryLink(string name, bool outsideProject)
    {
        var target = CreateLinkedFile(name, outsideProject);

        Assert.Throws<UnauthorizedAccessException>(() =>
            _validator.ResolveContainedPath(_project, Path.GetRelativePath(_project, target)));
        Assert.Throws<UnauthorizedAccessException>(() =>
            SafePathGuard.EnsureContainedPath(_project, target, targetMustExist: true));
    }

    [Theory]
    [MemberData(nameof(WhitespaceNames))]
    public async Task ModelReadCannotTraverseWhitespaceNamedInternalDirectoryLink(string name)
    {
        var target = CreateLinkedFile(name, outsideProject: false);
        var relative = Path.GetRelativePath(_project, target);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tool.ReadFileAsync(_project, relative, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tool.ComputeFileHashAsync(_project, relative, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OrdinaryDirectoryLinksRemainRejected(bool outsideProject, bool modelRead)
    {
        var target = CreateLinkedFile("ordinary-link", outsideProject);
        var relative = Path.GetRelativePath(_project, target);
        if (modelRead)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _tool.ReadFileAsync(_project, relative, CancellationToken.None));
        else
            Assert.Throws<UnauthorizedAccessException>(() => _validator.ResolveContainedPath(_project, relative));
    }

    [Theory]
    [MemberData(nameof(ReadableFileNames))]
    public async Task RealFileReadAndHashPreserveExactWhitespaceFileIdentity(string name)
    {
        const string content = "public sealed class ExactPathContent {}";
        AddFile(Path.Combine(_project, name), content);

        Assert.Equal(content, await _tool.ReadFileAsync(_project, name, CancellationToken.None));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
            await _tool.ComputeFileHashAsync(_project, name, CancellationToken.None));
    }

    private string CreateLinkedFile(string name, bool outsideProject)
    {
        var destination = Path.Combine(outsideProject ? _container : _project, "destination");
        AddDirectory(destination);
        AddFile(Path.Combine(destination, "Value.cs"), "public sealed class LinkDestination {}");
        if (name != name.Trim()) AddTrimmedDecoy(name);
        var link = Path.Combine(_project, name);
        AssertOwned(link);
        AssertOwned(destination);
        Assert.False(Directory.Exists(link));
        Assert.False(File.Exists(link));
        _links.Add(link);
        // Failure to create the real link fails the test; it is never reported as a skipped/passing probe.
        Assert.True(FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(link, destination));
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        return Path.Combine(link, "Value.cs");
    }

    private void AddTrimmedDecoy(string name)
    {
        var parent = _project;
        if (name.Trim().Length > 0)
        {
            parent = Path.Combine(parent, name.Trim());
            AddDirectory(parent);
        }
        AddFile(Path.Combine(parent, "Value.cs"), "public sealed class DecoyContent {}");
    }

    private void AssertOwned(string path)
    {
        var full = Path.GetFullPath(path);
        Assert.True(full == _container || full.StartsWith(_container + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private void AddDirectory(string path)
    {
        AssertOwned(path);
        Assert.False(Directory.Exists(path));
        Assert.False(File.Exists(path));
        Directory.CreateDirectory(path);
        _directories.Add(path);
    }

    private void AddFile(string path, string content)
    {
        AssertOwned(path);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        _files.Add(path);
        stream.Write(Encoding.UTF8.GetBytes(content));
    }

    public void Dispose()
    {
        // Remove only recorded links themselves, then exact owned files and empty directories. Never recurse.
        foreach (var link in _links.AsEnumerable().Reverse())
        {
            AssertOwned(link);
            if (!Directory.Exists(link)) continue;
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            Directory.Delete(link, recursive: false);
        }
        foreach (var file in _files.AsEnumerable().Reverse())
        {
            AssertOwned(file);
            Assert.False((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0);
            File.Delete(file);
        }
        foreach (var directory in _directories.AsEnumerable().Reverse())
        {
            AssertOwned(directory);
            Assert.False((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0);
            Directory.Delete(directory, recursive: false);
        }
    }
}
