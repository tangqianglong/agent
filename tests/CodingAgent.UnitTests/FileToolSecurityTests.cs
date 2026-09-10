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

    public static IEnumerable<object[]> PuttyPrivateKeyInputs()
    {
        foreach (var version in new[] { "2", "3", "999" })
            foreach (var encryption in new[] { "none", "aes256-cbc" })
                foreach (var codec in Enumerable.Range(0, 6))
                    yield return [version, encryption, codec];
    }

    internal static Encoding PuttyTestEncoding(int codec) => codec switch
    {
        0 => new UTF8Encoding(false, true),
        1 => new UTF8Encoding(true, true),
        2 => new UnicodeEncoding(false, true, true),
        3 => new UnicodeEncoding(true, true, true),
        4 => new UTF32Encoding(false, true, true),
        _ => new UTF32Encoding(true, true, true)
    };

    internal static string PuttyTestContent(string version, string encryption, int codec)
    {
        // Deliberately invalid, non-base64 material: never a usable private key.
        var header = $"PuTTY-User-Key-File-{version}: ssh-ed25519";
        if (codec % 2 != 0) header = header.ToLowerInvariant();
        return "class OwnedSyntheticPuttyCanary607 { }\n/* 世界 🌍\n" + new string('x', 1024) +
               $"\n{header}\nEncryption: {encryption}\nPublic-Lines: 1\n!invalid-public!\n" +
               "Private-Lines: 1\n!invalid-private!\nPrivate-MAC: !invalid-mac!\n*/";
    }

    [Theory]
    [MemberData(nameof(PuttyPrivateKeyInputs))]
    public async Task PuttyPrivateKey_ReadHashAndSearchDenyDisguisedContent(string version, string encryption, int codec)
    {
        const string relative = "readable.md";
        var content = PuttyTestContent(version, encryption, codec);
        var path = Path.Combine(_project, relative);
        await File.WriteAllTextAsync(path, content, PuttyTestEncoding(codec));
        var before = await File.ReadAllBytesAsync(path);
        Assert.False(SensitiveFilePolicy.IsSensitiveRelativePath(relative));

        var read = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _sut.ReadFileAsync(_project, relative, CancellationToken.None));
        var hash = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _sut.ComputeFileHashAsync(_project, relative, CancellationToken.None));
        foreach (var error in new[] { read, hash })
        {
            Assert.Equal("File content is sensitive and cannot be sent to the model.", error.Message);
            Assert.Null(error.InnerException);
            Assert.Empty(error.Data);
            Assert.DoesNotContain("OwnedSyntheticPuttyCanary607", error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(_project, error.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Empty(await _sut.SearchFilesAsync(_project, "OwnedSyntheticPuttyCanary607", 10, CancellationToken.None));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("identity.ppk")]
    [InlineData("IDENTITY.PPK")]
    [InlineData("nested/identity.PpK")]
    [InlineData("nested/README.ppk")]
    public async Task PuttyPrivateKey_PathPolicyHidesOpaqueKeyFiles(string relative)
    {
        var path = Path.Combine(_project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string content = "OwnedOpaquePutty607";
        await File.WriteAllTextAsync(path, content);
        Assert.False(SensitiveFilePolicy.ContainsSensitiveContent(content));
        Assert.True(SensitiveFilePolicy.IsSensitiveRelativePath(relative));
        Assert.DoesNotContain(relative, await _sut.ListFilesAsync(_project, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _sut.ReadFileAsync(_project, relative, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _sut.ComputeFileHashAsync(_project, relative, CancellationToken.None));
        Assert.Empty(await _sut.SearchFilesAsync(_project, content, 10, CancellationToken.None));
        Assert.Equal(content, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("ssh-ed25519 !synthetic-public-not-base64! comment")]
    [InlineData("---- BEGIN SSH2 PUBLIC KEY ----\n!synthetic-public!\n---- END SSH2 PUBLIC KEY ----")]
    [InlineData("Use PuTTYgen to keep private material outside this repository.")]
    public async Task PuttyPrivateKey_PublicKeysAndOrdinaryDocumentationRemainReadable(string content)
    {
        await File.WriteAllTextAsync(Path.Combine(_project, "public.md"), content);
        Assert.False(SensitiveFilePolicy.ContainsSensitiveContent(content));
        Assert.Equal(content, await _sut.ReadFileAsync(_project, "public.md", CancellationToken.None));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
            await _sut.ComputeFileHashAsync(_project, "public.md", CancellationToken.None));
    }

    public static IEnumerable<object[]> PrivateArmorInputs()
    {
        foreach (var label in new[] { "PRIVATE KEY", "ENCRYPTED PRIVATE KEY", "RSA PRIVATE KEY", "DSA PRIVATE KEY", "EC PRIVATE KEY", "OPENSSH PRIVATE KEY", "PGP PRIVATE KEY BLOCK" })
            foreach (var ending in new[] { false, true })
                foreach (var codec in Enumerable.Range(0, 6))
                    yield return [label, ending, codec];
    }

    [Theory]
    [MemberData(nameof(PrivateArmorInputs))]
    public async Task ReadHashAndSearch_RejectPrivateArmorInOrdinaryFileWithoutLeakingContent(string label, bool ending, int codec)
    {
        // Fake canary only: neither valid base64 nor usable key material. An END-only
        // fragment must also be denied, without requiring successful key deserialization.
        const string canary = "OwnedSyntheticArmor502";
        var boundary = $"-----{(ending ? "END" : "BEGIN")} {label}-----";
        if (codec % 2 != 0) boundary = boundary.ToLowerInvariant();
        var content = "before\n世界 🌍\n" + canary + "\n" + new string('x', 1024) + "\n" + boundary;
        var encoding = codec switch
        {
            0 => (Encoding)new UTF8Encoding(false, true),
            1 => new UTF8Encoding(true, true),
            2 => new UnicodeEncoding(false, true, true),
            3 => new UnicodeEncoding(true, true, true),
            4 => new UTF32Encoding(false, true, true),
            _ => new UTF32Encoding(true, true, true)
        };
        var path = Path.Combine(_project, "readable.md");
        await File.WriteAllTextAsync(path, content, encoding);
        var before = await File.ReadAllBytesAsync(path);
        Assert.False(SensitiveFilePolicy.IsSensitiveRelativePath("readable.md"));

        var read = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _sut.ReadFileAsync(_project, "readable.md", CancellationToken.None));
        var hash = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _sut.ComputeFileHashAsync(_project, "readable.md", CancellationToken.None));
        foreach (var error in new[] { read, hash })
        {
            Assert.Equal("File content is sensitive and cannot be sent to the model.", error.Message);
            Assert.Null(error.InnerException);
            Assert.Empty(error.Data);
            Assert.DoesNotContain(canary, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(_project, error.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Empty(await _sut.SearchFilesAsync(_project, canary, 10, CancellationToken.None));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("-----BEGIN PUBLIC KEY-----")]
    [InlineData("-----END RSA PUBLIC KEY-----")]
    [InlineData("-----BEGIN CERTIFICATE-----")]
    [InlineData("-----BEGIN CERTIFICATE REQUEST-----")]
    [InlineData("-----BEGIN PGP PUBLIC KEY BLOCK-----")]
    [InlineData("-----BEGIN PGP SIGNATURE-----")]
    [InlineData("Use a private key stored outside the repository. 世界 🌍")]
    public async Task ReadHashAndSearch_PreservePublicArmorAndOrdinaryDocumentation(string marker)
    {
        const string canary = "OwnedPublicArmor502";
        var content = canary + "\n" + marker;
        await File.WriteAllTextAsync(Path.Combine(_project, "public.md"), content);
        Assert.False(SensitiveFilePolicy.ContainsSensitiveContent(content));
        Assert.Equal(content, await _sut.ReadFileAsync(_project, "public.md", CancellationToken.None));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
            await _sut.ComputeFileHashAsync(_project, "public.md", CancellationToken.None));
        Assert.Contains(await _sut.SearchFilesAsync(_project, canary, 10, CancellationToken.None),
            result => result.RelativePath == "public.md" && result.Snippet.Contains(canary, StringComparison.Ordinal));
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

