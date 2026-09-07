using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class FileToolSecurityTests : IDisposable
{
    private readonly string _container = Path.Combine(Path.GetTempPath(), "coding-agent-file-tool", Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly FileTool _sut;

    public FileToolSecurityTests()
    {
        _project = Path.Combine(_container, "project");
        Directory.CreateDirectory(_project);
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_container] });
        var options = new AgentOptions();
        _sut = new FileTool(validator, new ProjectIndexer(options), options);
    }

    [Fact]
    public async Task ListFiles_HidesSensitiveFilesAndDirectories()
    {
        Directory.CreateDirectory(Path.Combine(_project, "src"));
        Directory.CreateDirectory(Path.Combine(_project, "secrets"));
        Directory.CreateDirectory(Path.Combine(_project, ".aws"));
        await File.WriteAllTextAsync(Path.Combine(_project, "src", "Program.cs"), "class Program { }");
        await File.WriteAllTextAsync(Path.Combine(_project, ".env.production"), "TOKEN=value");
        await File.WriteAllTextAsync(Path.Combine(_project, "credentials.json"), "{\"token\":\"value\"}");
        await File.WriteAllTextAsync(Path.Combine(_project, "certificate.pem"), "secret");
        await File.WriteAllTextAsync(Path.Combine(_project, "NuGet.Config"), "secret");
        await File.WriteAllTextAsync(Path.Combine(_project, ".npmrc"), "secret");
        await File.WriteAllTextAsync(Path.Combine(_project, "secrets", "Hidden.cs"), "class Hidden { }");
        await File.WriteAllTextAsync(Path.Combine(_project, ".aws", "credentials"), "secret");

        var files = await _sut.ListFilesAsync(_project, CancellationToken.None);

        Assert.Contains("src/Program.cs", files);
        Assert.DoesNotContain(files, path => path.Contains("env", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path => path.Contains("credential", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path => path.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path => path.EndsWith(".pem", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path => path.Contains("nuget", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path => path.Contains("npmrc", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(await _sut.SearchFilesAsync(_project, "credential-value Hidden", 10, CancellationToken.None));
    }

    [Fact]
    public async Task ListFiles_RejectsProjectTreeEntryBudgetPlusOneWithoutLeakingRoot()
    {
        for (var index = 0; index < 8; index++)
            await File.WriteAllTextAsync(Path.Combine(_project, $"file-{index:D2}.txt"), "x");
        var sut = CreateSut(maxProjectTreeEntries: 3);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.ListFilesAsync(_project, CancellationToken.None));

        Assert.Equal(SafeFileTree.EntryLimitExceededMessage, error.Message);
        Assert.DoesNotContain(_project, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListFiles_RejectsReadableFileCountBudgetPlusOneWithoutLeakingRoot()
    {
        await File.WriteAllTextAsync(Path.Combine(_project, "one.txt"), "1");
        await File.WriteAllTextAsync(Path.Combine(_project, "two.txt"), "2");
        var sut = CreateSut(maxWorkspaceFiles: 1);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            sut.ListFilesAsync(_project, CancellationToken.None));

        Assert.Equal("可列出的项目文件数量超过允许上限，已拒绝继续。", error.Message);
        Assert.DoesNotContain(_project, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadFile_AllowsOrdinarySource_ButRejectsSensitiveTraversalAndMissingFiles()
    {
        Directory.CreateDirectory(Path.Combine(_project, "src"));
        await File.WriteAllTextAsync(Path.Combine(_project, "src", "CredentialsService.cs"), "class CredentialsService { }");
        await File.WriteAllTextAsync(Path.Combine(_project, "credentials.json"), "secret");

        Assert.Equal("class CredentialsService { }", await _sut.ReadFileAsync(_project, "src/CredentialsService.cs", CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _sut.ReadFileAsync(_project, "credentials.json", CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _sut.ReadFileAsync(_project, "../outside.txt", CancellationToken.None));
        await Assert.ThrowsAnyAsync<IOException>(() => _sut.ReadFileAsync(_project, "missing.cs", CancellationToken.None));
    }


    [Fact]
    public async Task ReadAndHash_UseConfiguredByteLimitWithoutLeakingAbsolutePath()
    {
        Directory.CreateDirectory(Path.Combine(_project, "src"));
        const string smallContent = "small source";
        var smallPath = Path.Combine(_project, "src", "Small.cs");
        var largePath = Path.Combine(_project, "src", "Large.cs");
        await File.WriteAllTextAsync(smallPath, smallContent, new UTF8Encoding(false));
        await File.WriteAllTextAsync(largePath, new string('x', 33), new UTF8Encoding(false));
        var sut = CreateSut(maxIndexFileBytes: 32);

        Assert.Equal(smallContent, await sut.ReadFileAsync(_project, "src/Small.cs", CancellationToken.None));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(smallContent))),
            await sut.ComputeFileHashAsync(_project, "src/Small.cs", CancellationToken.None));

        var readError = await Assert.ThrowsAsync<IOException>(() =>
            sut.ReadFileAsync(_project, "src/Large.cs", CancellationToken.None));
        var hashError = await Assert.ThrowsAsync<IOException>(() =>
            sut.ComputeFileHashAsync(_project, "src/Large.cs", CancellationToken.None));
        Assert.Equal("文件超过允许的模型读取大小限制，已拒绝读取。", readError.Message);
        Assert.Equal(readError.Message, hashError.Message);
        Assert.DoesNotContain(_project, readError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_project, hashError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadFile_RejectsFileSymbolicLink()
    {
        var outside = Path.Combine(_container, "outside.txt");
        var link = Path.Combine(_project, "linked.txt");
        await File.WriteAllTextAsync(outside, "external secret");
        if (!FileSecurityTestHelpers.TryCreateFileSymbolicLink(link, outside)) return;

        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _sut.ReadFileAsync(_project, "linked.txt", CancellationToken.None));
            var files = await _sut.ListFilesAsync(_project, CancellationToken.None);
            Assert.DoesNotContain("linked.txt", files);
        }
        finally
        {
            File.Delete(link);
        }
    }

    [Fact]
    public async Task ListAndRead_RejectDirectoryJunctionWithoutExposingTarget()
    {
        var outside = Path.Combine(_container, "outside-directory");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "ExternalSecret.cs"), "class ExternalSecret { }");
        var link = Path.Combine(_project, "linked-directory");
        if (!FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(link, outside)) return;

        try
        {
            var files = await _sut.ListFilesAsync(_project, CancellationToken.None);
            Assert.DoesNotContain(files, path => path.Contains("linked-directory", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(files, path => path.Contains("ExternalSecret", StringComparison.OrdinalIgnoreCase));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                _sut.ReadFileAsync(_project, "linked-directory/ExternalSecret.cs", CancellationToken.None));
        }
        finally
        {
            FileSecurityTestHelpers.DeleteDirectoryLinkIfPresent(link);
        }
    }


    private FileTool CreateSut(
        int maxIndexFileBytes = 2_000_000,
        int maxProjectTreeEntries = 250_000,
        int maxWorkspaceFiles = 100_000)
    {
        var options = new AgentOptions
        {
            MaxIndexFileBytes = maxIndexFileBytes,
            MaxProjectTreeEntries = maxProjectTreeEntries,
            MaxWorkspaceFiles = maxWorkspaceFiles
        };
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_container] });
        return new FileTool(validator, new ProjectIndexer(options), options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_container)) Directory.Delete(_container, true);
    }
}

