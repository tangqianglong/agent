using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Evaluation;
using CodingAgent.Domain.Models;
using CodingAgent.Evaluation;

namespace CodingAgent.IntegrationTests;

public sealed class EvaluationCommandTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-evaluation-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Gate_ExactTaskSet_WritesVersionedEvidenceAndReturnsSuccess()
    {
        var fixture = await CreateFixtureAsync(("build-task", "sensitive compile prompt", true));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence, "--json"],
            output,
            error,
            CancellationToken.None);

        Assert.True(exitCode == EvaluationCommand.SuccessExitCode, error.ToString());
        Assert.Equal(string.Empty, error.ToString());
        var evidence = JsonSerializer.Deserialize<AgentEvaluationEvidence>(await File.ReadAllTextAsync(fixture.Evidence), JsonOptions);
        Assert.NotNull(evidence);
        Assert.Equal(AgentEvaluationContract.EvidenceSchemaVersion, evidence.SchemaVersion);
        Assert.True(evidence.InputValid);
        Assert.True(evidence.Passed);
        Assert.StartsWith("sha256:", evidence.SuiteArtifactSha256, StringComparison.Ordinal);
        Assert.StartsWith("sha256:", evidence.InputArtifactSha256, StringComparison.Ordinal);
        Assert.Equal("production-fixtures", evidence.FixtureRegistryId);
        Assert.Equal("v1", evidence.FixtureRegistryVersion);
        Assert.Equal(evidence.FixtureDigest, evidence.VerifiedFixtureDigest);
        Assert.Equal(
            "sha256:" + Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(fixture.Registry))).ToLowerInvariant(),
            evidence.FixtureRegistryArtifactSha256);
        Assert.Equal(1, evidence.FixtureFiles);
        Assert.True(evidence.FixtureBytes > 0);
        var persistedBytes = await File.ReadAllBytesAsync(fixture.Evidence);
        Assert.NotEmpty(persistedBytes);
        Assert.Equal((byte)'\n', persistedBytes[^1]);
        Assert.False(persistedBytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        var evidenceJson = Encoding.UTF8.GetString(persistedBytes);
        Assert.DoesNotContain("sensitive compile prompt", evidenceJson, StringComparison.Ordinal);
        Assert.DoesNotContain("/fixture", evidenceJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private benchmark fixture", evidenceJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_ThresholdRegression_WritesEvidenceAndReturnsFour()
    {
        var fixture = await CreateFixtureAsync(("compile", "compile", false));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.ThresholdFailureExitCode, exitCode);
        Assert.True(File.Exists(fixture.Evidence));
        Assert.Contains("Regression gate     : BLOCKED", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("success-rate-below-minimum", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_MissingReviewedTask_ReturnsThreeWithoutCherryPicking()
    {
        var fixture = await CreateFixtureAsync(("compile", "compile", true), ("test", "test", true));
        File.Delete(Directory.EnumerateFiles(fixture.Jobs).Order(StringComparer.Ordinal).Last());
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.True(File.Exists(fixture.Evidence));
        Assert.Contains("Input contract      : INVALID", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_UnknownSuiteProperty_IsRejectedByStrictParser()
    {
        var fixture = await CreateFixtureAsync(("build-task", "sensitive compile prompt", true));
        var suiteJson = await File.ReadAllTextAsync(fixture.Suite);
        await File.WriteAllTextAsync(fixture.Suite, suiteJson.Replace("{", "{\n  \"unexpected\": true,", StringComparison.Ordinal));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("invalid", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_DuplicateSuiteProperty_IsRejectedBeforeEvidenceWrite()
    {
        var fixture = await CreateFixtureAsync(("build-task", "sensitive compile prompt", true));
        var suiteJson = await File.ReadAllTextAsync(fixture.Suite);
        var property = "\"schemaVersion\": \"coding-agent-evaluation-suite/v1\"";
        Assert.Contains(property, suiteJson, StringComparison.Ordinal);
        await File.WriteAllTextAsync(fixture.Suite, suiteJson.Replace(property, property + ",\n  " + property, StringComparison.Ordinal));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("duplicate property", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_DuplicateNestedJobProperty_IsRejectedBeforeEvidenceWrite()
    {
        var fixture = await CreateFixtureAsync(("build-task", "sensitive compile prompt", true));
        var file = Assert.Single(Directory.EnumerateFiles(fixture.Jobs));
        var snapshot = await File.ReadAllTextAsync(file);
        var property = "\"task\": \"sensitive compile prompt\"";
        Assert.Contains(property, snapshot, StringComparison.Ordinal);
        await File.WriteAllTextAsync(file, snapshot.Replace(property, property + ",\n      " + property, StringComparison.Ordinal));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("duplicate property", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_UnknownJobRootProperty_IsRejectedBeforeEvidenceWrite()
    {
        var fixture = await CreateFixtureAsync(("build-task", "sensitive compile prompt", true));
        var file = Assert.Single(Directory.EnumerateFiles(fixture.Jobs));
        var snapshot = await File.ReadAllTextAsync(file);
        Assert.StartsWith("{", snapshot, StringComparison.Ordinal);
        await File.WriteAllTextAsync(file, "{\n  \"unexpected\": true," + snapshot[1..]);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("unknown root property", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_NonCanonicalUppercaseExtension_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "sensitive compile prompt", true));
        var file = Assert.Single(Directory.EnumerateFiles(fixture.Jobs));
        var temporary = Path.Combine(fixture.Jobs, "rename.tmp");
        var nonCanonical = Path.Combine(fixture.Jobs, Path.GetFileNameWithoutExtension(file) + ".JSON");
        File.Move(file, temporary);
        File.Move(temporary, nonCanonical);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("file name", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_OutputInsideInputDirectory_IsRejectedBeforeMutation()
    {
        var fixture = await CreateFixtureAsync(("build-task", "sensitive compile prompt", true));
        var nestedOutput = Path.Combine(fixture.Jobs, "evidence.json");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", nestedOutput],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.ReadWriteFailureExitCode, exitCode);
        Assert.False(File.Exists(nestedOutput));
    }

    [Fact]
    public async Task Gate_ExistingEvidence_IsPreservedAndReturnsReadWriteFailure()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var existing = Encoding.UTF8.GetBytes("reviewed-evidence-must-survive\n");
        await File.WriteAllBytesAsync(fixture.Evidence, existing);

        var (exitCode, output, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.ReadWriteFailureExitCode, exitCode);
        Assert.Equal(string.Empty, output);
        Assert.Contains("already exists", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unique output path", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never overwrites", error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(existing, await File.ReadAllBytesAsync(fixture.Evidence));
    }

    [Fact]
    public async Task EvidencePublisher_OutputAppearingDuringPublication_IsPreserved()
    {
        var parent = Path.Combine(_root, "publication-race");
        Directory.CreateDirectory(parent);
        var outputPath = Path.Combine(parent, "evaluation-evidence.json");
        var generated = Encoding.UTF8.GetBytes("{\"schemaVersion\":\"generated\"}\n");
        var competing = Encoding.UTF8.GetBytes("{\"schemaVersion\":\"competing\"}\n");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EvaluationEvidencePublisher.PublishAsync(
                outputPath,
                generated,
                CancellationToken.None,
                async (_, destination, cancellationToken) =>
                {
                    await File.WriteAllBytesAsync(destination, competing, cancellationToken);
                }));

        Assert.Contains("appeared during publication", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never overwrites", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(competing, await File.ReadAllBytesAsync(outputPath));
        Assert.Equal([outputPath], Directory.EnumerateFiles(parent).ToArray());
    }

    [Fact]
    public async Task Gate_OutputDirectoryAlias_IsRejectedBeforeEvidenceMutationWhenSupported()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var alias = Path.Combine(_root, "artifact-directory-alias");
        try
        {
            Directory.CreateSymbolicLink(alias, fixture.Jobs);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            if (OperatingSystem.IsLinux())
                Assert.Fail($"Protected Linux evaluation tests require directory symlink support: {exception.Message}");
            return;
        }

        var aliasedOutput = Path.Combine(alias, "evaluation-evidence.json");
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", aliasedOutput],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.ReadWriteFailureExitCode, exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Contains("stable, canonical non-link directory", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(fixture.Jobs, "evaluation-evidence.json")));
    }

    [Fact]
    public async Task JobLoader_RootSymlinkOrReparsePoint_IsRejectedWhenSupported()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var alias = Path.Combine(_root, "job-root-alias");
        try
        {
            Directory.CreateSymbolicLink(alias, fixture.Jobs);
        }
        catch (Exception createException) when (createException is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            if (OperatingSystem.IsLinux())
                Assert.Fail($"Protected Linux evaluation tests require directory symlink support: {createException.Message}");
            return;
        }

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationCommand.LoadExactJobSetAsync(alias, CancellationToken.None));

        Assert.Contains("without following links", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_JobFilenameIdentityMismatch_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "sensitive compile prompt", true));
        var file = Assert.Single(Directory.EnumerateFiles(fixture.Jobs));
        File.Move(file, Path.Combine(fixture.Jobs, $"{Guid.NewGuid():N}.json"));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("file name", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_MissingFixtureFile_IsRejectedBeforeEvidenceWrite()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        File.Delete(Path.Combine(fixture.FixtureRoot, "workspace", "input.txt"));

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("Fixture root", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_ExtraFixtureFile_IsRejectedBeforeEvidenceWrite()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        await File.WriteAllTextAsync(Path.Combine(fixture.FixtureRoot, "workspace", "extra.txt"), "extra");

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("Fixture root", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_MutatedFixtureBytes_AreRejectedWithoutLeakingContent()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        const string secret = "ultra-secret-mutated-fixture-content";
        await File.WriteAllTextAsync(Path.Combine(fixture.FixtureRoot, "workspace", "input.txt"), secret);

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("SHA-256", error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secret, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_RegistryPathTraversal_IsRejectedBeforeFileAccess()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var registry = await ReadRegistryAsync(fixture.Registry);
        registry.Fixtures[0].Path = "../outside.txt";
        await WriteRegistryAsync(fixture.Registry, registry);

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("Fixture path", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_DuplicateRegistryProperty_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var json = await File.ReadAllTextAsync(fixture.Registry);
        var property = $"\"schemaVersion\": \"{AgentEvaluationContract.FixtureRegistrySchemaVersion}\"";
        Assert.Contains(property, json, StringComparison.Ordinal);
        await File.WriteAllTextAsync(
            fixture.Registry,
            json.Replace(property, property + ",\n  " + property, StringComparison.Ordinal),
            new UTF8Encoding(false));

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("duplicate property", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("bom")]
    [InlineData("crlf")]
    [InlineData("nul")]
    [InlineData("invalid-utf8")]
    public async Task Gate_NonCanonicalRegistryEncoding_IsRejected(string mutation)
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var bytes = await File.ReadAllBytesAsync(fixture.Registry);
        bytes = mutation switch
        {
            "bom" => [0xef, 0xbb, 0xbf, .. bytes],
            "crlf" => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\n", "\r\n", StringComparison.Ordinal)),
            "nul" => [.. bytes, 0],
            "invalid-utf8" => [.. bytes, 0xff],
            _ => throw new InvalidOperationException()
        };
        await File.WriteAllBytesAsync(fixture.Registry, bytes);

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("registry", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_SuiteFixtureDigestMismatch_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var suite = JsonSerializer.Deserialize<AgentEvaluationSuite>(await File.ReadAllTextAsync(fixture.Suite), JsonOptions)!;
        suite.FixtureDigest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        await File.WriteAllTextAsync(fixture.Suite, JsonSerializer.Serialize(suite, JsonOptions), new UTF8Encoding(false));

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("fixture registry digest", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FixtureVerifier_ContentDriftBetweenStableReads_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var suite = JsonSerializer.Deserialize<AgentEvaluationSuite>(await File.ReadAllTextAsync(fixture.Suite), JsonOptions)!;
        var mutated = false;

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationFixtureRegistryVerifier.VerifyAsync(
                fixture.FixtureRoot,
                fixture.Registry,
                suite,
                CancellationToken.None,
                async (path, cancellationToken) =>
                {
                    if (mutated) return;
                    mutated = true;
                    await File.WriteAllTextAsync(path, "changed-between-reads", cancellationToken);
                }));

        Assert.Contains("changed during stable verification", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("changed-between-reads", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FixtureVerifier_RootIdentityReplacementWithSameFiles_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var suite = JsonSerializer.Deserialize<AgentEvaluationSuite>(
            await File.ReadAllTextAsync(fixture.Suite),
            JsonOptions)!;
        var displaced = fixture.FixtureRoot + ".displaced";
        var expectedFiles = Directory.EnumerateFiles(fixture.FixtureRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(fixture.FixtureRoot, path))
            .Order(StringComparer.Ordinal)
            .ToArray();

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationFixtureRegistryVerifier.VerifyAsync(
                fixture.FixtureRoot,
                fixture.Registry,
                suite,
                CancellationToken.None,
                beforeStableReread: null,
                afterInitialDirectoryIdentityCapture: (path, _) =>
                {
                    Directory.Move(path, displaced);
                    Directory.CreateDirectory(path);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(displaced))
                    {
                        var destination = Path.Combine(path, Path.GetFileName(entry));
                        if (Directory.Exists(entry))
                            Directory.Move(entry, destination);
                        else
                            File.Move(entry, destination);
                    }
                    return ValueTask.CompletedTask;
                }));

        Assert.Contains("root directory identity changed during verification", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            expectedFiles,
            Directory.EnumerateFiles(fixture.FixtureRoot, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(fixture.FixtureRoot, path))
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task FixtureVerifier_PreviouslyVerifiedContentDrift_IsRejectedByFinalPass()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var secondPath = Path.Combine(fixture.FixtureRoot, "workspace", "second.txt");
        var secondBytes = Encoding.UTF8.GetBytes("second fixture");
        await File.WriteAllBytesAsync(secondPath, secondBytes);

        var registry = await ReadRegistryAsync(fixture.Registry);
        registry.Fixtures.Add(new AgentEvaluationFixtureEntry
        {
            Path = "workspace/second.txt",
            Kind = "file",
            Length = secondBytes.Length,
            Sha256 = "sha256:" + Convert.ToHexString(SHA256.HashData(secondBytes)).ToLowerInvariant()
        });
        registry.Fixtures = registry.Fixtures.OrderBy(entry => entry.Path, StringComparer.Ordinal).ToList();
        registry.TotalFiles = registry.Fixtures.Count;
        registry.TotalBytes = registry.Fixtures.Sum(entry => entry.Length);
        registry.FixtureDigest = AgentEvaluationContract.ComputeFixtureSetDigest(registry.Fixtures);
        await WriteRegistryAsync(fixture.Registry, registry);

        var suite = JsonSerializer.Deserialize<AgentEvaluationSuite>(await File.ReadAllTextAsync(fixture.Suite), JsonOptions)!;
        suite.FixtureDigest = registry.FixtureDigest;
        await File.WriteAllTextAsync(fixture.Suite, JsonSerializer.Serialize(suite, JsonOptions), new UTF8Encoding(false));
        var firstPath = Path.Combine(fixture.FixtureRoot, "workspace", "input.txt");
        var mutated = false;

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationFixtureRegistryVerifier.VerifyAsync(
                fixture.FixtureRoot,
                fixture.Registry,
                suite,
                CancellationToken.None,
                async (path, cancellationToken) =>
                {
                    if (mutated || !path.EndsWith("second.txt", StringComparison.Ordinal)) return;
                    mutated = true;
                    await File.WriteAllTextAsync(firstPath, "changed-after-earlier-stable-read", cancellationToken);
                }));

        Assert.Contains("changed after stable verification", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("changed-after-earlier-stable-read", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_FixtureSymlinkOrReparsePoint_IsRejectedWhenSupported()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var fixtureFile = Path.Combine(fixture.FixtureRoot, "workspace", "input.txt");
        var outside = Path.Combine(_root, "outside-fixture.txt");
        await File.WriteAllTextAsync(outside, "private benchmark fixture");
        File.Delete(fixtureFile);
        try
        {
            File.CreateSymbolicLink(fixtureFile, outside);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            await File.WriteAllTextAsync(fixtureFile, "private benchmark fixture");
            if (OperatingSystem.IsLinux())
                Assert.Fail($"Protected Linux evaluation tests require file symlink support: {exception.Message}");
            return;
        }

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("symbolic links or reparse points", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("--fixture-root")]
    [InlineData("--fixture-registry")]
    public async Task Gate_MissingRequiredFixtureOption_ReturnsUsageWithoutEvidence(string omittedOption)
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var arguments = new List<string>
        {
            "gate",
            "--jobs", fixture.Jobs,
            "--suite", fixture.Suite,
            "--fixture-root", fixture.FixtureRoot,
            "--fixture-registry", fixture.Registry,
            "--output", fixture.Evidence
        };
        var optionIndex = arguments.IndexOf(omittedOption);
        Assert.True(optionIndex > 0);
        arguments.RemoveRange(optionIndex, 2);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(arguments, output, error, CancellationToken.None);

        Assert.Equal(EvaluationCommand.UsageErrorExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("requires --jobs", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_DuplicateOption_IsRejectedBeforeReadingInputs()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            [
                "gate",
                "--jobs", fixture.Jobs,
                "--suite", fixture.Suite,
                "--fixture-root", fixture.FixtureRoot,
                "--fixture-registry", fixture.Registry,
                "--output", fixture.Evidence,
                "--suite", fixture.Suite
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.UsageErrorExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("only be specified once", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_OutputInsideFixtureRoot_IsRejectedBeforeMutation()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var nestedOutput = Path.Combine(fixture.FixtureRoot, "evidence.json");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", nestedOutput],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.ReadWriteFailureExitCode, exitCode);
        Assert.False(File.Exists(nestedOutput));
        Assert.Contains("immutable fixture root", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_RegistryInsideFixtureRoot_IsRejectedBeforeMutation()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var nestedRegistry = Path.Combine(fixture.FixtureRoot, "fixture-registry.json");
        File.Move(fixture.Registry, nestedRegistry);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", nestedRegistry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.ReadWriteFailureExitCode, exitCode);
        Assert.False(File.Exists(fixture.Evidence));
        Assert.Contains("outside the immutable fixture root", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FixtureVerifier_FileSetDriftDuringVerification_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var suite = JsonSerializer.Deserialize<AgentEvaluationSuite>(await File.ReadAllTextAsync(fixture.Suite), JsonOptions)!;
        var injected = false;

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationFixtureRegistryVerifier.VerifyAsync(
                fixture.FixtureRoot,
                fixture.Registry,
                suite,
                CancellationToken.None,
                async (_, cancellationToken) =>
                {
                    if (injected) return;
                    injected = true;
                    await File.WriteAllTextAsync(
                        Path.Combine(fixture.FixtureRoot, "workspace", "unexpected.txt"),
                        "late fixture",
                        cancellationToken);
                }));

        Assert.Contains("file set changed during verification", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_HardLinkedFixtureFile_IsRejectedWhenSupported()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var fixtureFile = Path.Combine(fixture.FixtureRoot, "workspace", "input.txt");
        var alias = Path.Combine(_root, "fixture-hardlink-alias.txt");
        var hardLinkCreated = TryCreateHardLink(alias, fixtureFile);
        if (OperatingSystem.IsLinux())
            Assert.True(hardLinkCreated, "Protected Linux evaluation tests require hardlink support.");
        if (!hardLinkCreated) return;

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("hard-linked", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_HardLinkedSuite_IsRejectedWhenSupported()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var alias = Path.Combine(_root, "suite-hardlink-alias.json");
        var hardLinkCreated = TryCreateHardLink(alias, fixture.Suite);
        if (OperatingSystem.IsLinux())
            Assert.True(hardLinkCreated, "Protected Linux evaluation tests require hardlink support.");
        if (!hardLinkCreated) return;

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("hard-linked", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gate_HardLinkedJobFile_IsRejectedWhenSupported()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var jobFile = Assert.Single(Directory.EnumerateFiles(fixture.Jobs));
        var alias = Path.Combine(_root, "job-hardlink-alias.json");
        var hardLinkCreated = TryCreateHardLink(alias, jobFile);
        if (OperatingSystem.IsLinux())
            Assert.True(hardLinkCreated, "Protected Linux evaluation tests require hardlink support.");
        if (!hardLinkCreated) return;

        var (exitCode, _, error) = await RunGateAsync(fixture);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("hard-linked", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReviewedSuite_ContentDriftBetweenStableReads_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var original = await File.ReadAllTextAsync(fixture.Suite);
        var mutated = false;

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationFixtureRegistryVerifier.ReadStableFileAsync(
                fixture.Suite,
                root: null,
                EvaluationCommand.MaximumSuiteBytes,
                captureBytes: true,
                async (path, cancellationToken) =>
                {
                    if (mutated) return;
                    mutated = true;
                    await File.WriteAllTextAsync(path, original + "\n", cancellationToken);
                },
                CancellationToken.None));

        Assert.Contains("changed during stable verification", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task JobLoader_ContentDriftBetweenStableReads_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var mutated = false;

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationCommand.LoadExactJobSetAsync(
                fixture.Jobs,
                CancellationToken.None,
                async (path, cancellationToken) =>
                {
                    if (mutated) return;
                    mutated = true;
                    await File.AppendAllTextAsync(path, "\n", cancellationToken);
                }));

        Assert.Contains("changed during stable verification", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task JobLoader_FileSetDriftDuringVerification_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var injected = false;

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationCommand.LoadExactJobSetAsync(
                fixture.Jobs,
                CancellationToken.None,
                async (_, cancellationToken) =>
                {
                    if (injected) return;
                    injected = true;
                    await File.WriteAllTextAsync(
                        Path.Combine(fixture.Jobs, $"{Guid.NewGuid():N}.json"),
                        "{}",
                        cancellationToken);
                }));

        Assert.Contains("file set changed during verification", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task JobLoader_RootIdentityReplacementWithSameFiles_IsRejected()
    {
        var fixture = await CreateFixtureAsync(
            ("build-task", "compile", true),
            ("test-task", "test", true));
        var displaced = fixture.Jobs + ".displaced";
        var expectedNames = Directory.EnumerateFiles(fixture.Jobs)
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationCommand.LoadExactJobSetAsync(
                fixture.Jobs,
                CancellationToken.None,
                beforeStableReread: null,
                afterInitialDirectoryIdentityCapture: (path, _) =>
                {
                    Directory.Move(path, displaced);
                    Directory.CreateDirectory(path);
                    foreach (var file in Directory.EnumerateFiles(displaced))
                    {
                        File.Move(file, Path.Combine(path, Path.GetFileName(file)));
                    }
                    return ValueTask.CompletedTask;
                }));

        Assert.Contains("directory identity changed during verification", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            expectedNames,
            Directory.EnumerateFiles(fixture.Jobs).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task JobLoader_PreviouslyVerifiedContentDrift_IsRejectedByFinalPass()
    {
        var fixture = await CreateFixtureAsync(
            ("build-task", "compile", true),
            ("test-task", "test", true));
        var files = Directory.EnumerateFiles(fixture.Jobs)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, files.Length);
        var mutated = false;

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationCommand.LoadExactJobSetAsync(
                fixture.Jobs,
                CancellationToken.None,
                async (path, cancellationToken) =>
                {
                    if (mutated || !path.Equals(files[1], StringComparison.Ordinal)) return;
                    mutated = true;
                    await File.AppendAllTextAsync(files[0], "\n", cancellationToken);
                }));

        Assert.Contains("changed after stable verification", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishRegistry_StableFixtureRoot_WritesDeterministicCanonicalRegistry()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var nested = Path.Combine(fixture.FixtureRoot, "docs");
        Directory.CreateDirectory(nested);
        await File.WriteAllTextAsync(Path.Combine(nested, "readme.md"), "benchmark documentation");
        await File.WriteAllBytesAsync(Path.Combine(fixture.FixtureRoot, "alpha.bin"), [0, 1, 2, 3]);
        var outputOne = Path.Combine(_root, "published", "fixture-registry-one.json");
        var outputTwo = Path.Combine(_root, "published", "fixture-registry-two.json");

        var first = await RunPublishRegistryAsync(fixture.FixtureRoot, outputOne, json: true);
        var second = await RunPublishRegistryAsync(fixture.FixtureRoot, outputTwo, json: false);

        Assert.Equal(EvaluationCommand.SuccessExitCode, first.ExitCode);
        Assert.Equal(EvaluationCommand.SuccessExitCode, second.ExitCode);
        Assert.Equal(string.Empty, first.Error);
        Assert.Equal(string.Empty, second.Error);
        Assert.Contains("fixtureDigest", first.Output, StringComparison.Ordinal);
        Assert.Contains("Fixture registry", second.Output, StringComparison.Ordinal);
        var firstBytes = await File.ReadAllBytesAsync(outputOne);
        var secondBytes = await File.ReadAllBytesAsync(outputTwo);
        Assert.Equal(firstBytes, secondBytes);
        Assert.Equal((byte)'\n', firstBytes[^1]);
        Assert.DoesNotContain((byte)'\r', firstBytes);
        Assert.False(firstBytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }));

        var registry = await ReadRegistryAsync(outputOne);
        Assert.Equal(AgentEvaluationContract.FixtureRegistrySchemaVersion, registry.SchemaVersion);
        Assert.Equal("production-fixtures", registry.RegistryId);
        Assert.Equal("v1", registry.RegistryVersion);
        Assert.Equal("production-smoke", registry.SuiteId);
        Assert.Equal("v1", registry.SuiteVersion);
        Assert.Equal(3, registry.TotalFiles);
        Assert.Equal(
            ["alpha.bin", "docs/readme.md", "workspace/input.txt"],
            registry.Fixtures.Select(entry => entry.Path));
        Assert.Equal(registry.FixtureDigest, AgentEvaluationContract.ComputeFixtureSetDigest(registry.Fixtures));
        Assert.Equal(registry.TotalBytes, registry.Fixtures.Sum(entry => entry.Length));

        var suite = JsonSerializer.Deserialize<AgentEvaluationSuite>(
            await File.ReadAllTextAsync(fixture.Suite),
            JsonOptions)!;
        suite.FixtureDigest = registry.FixtureDigest;
        var verification = await EvaluationFixtureRegistryVerifier.VerifyAsync(
            fixture.FixtureRoot,
            outputOne,
            suite,
            CancellationToken.None);
        Assert.Equal(registry.FixtureDigest, verification.VerifiedFixtureDigest);
        Assert.Equal(registry.TotalFiles, verification.TotalFiles);
        Assert.Equal(registry.TotalBytes, verification.TotalBytes);
    }

    [Fact]
    public async Task PublishRegistry_InvalidIdentifier_ReturnsThreeWithoutOutput()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var registryOutput = Path.Combine(_root, "published-invalid-id.json");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            [
                "publish-registry",
                "--fixture-root", fixture.FixtureRoot,
                "--registry-id", "INVALID/registry",
                "--registry-version", "v1",
                "--suite-id", "production-smoke",
                "--suite-version", "v1",
                "--output", registryOutput
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Contains("canonical identifier grammar", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(registryOutput));
    }

    [Fact]
    public async Task PublishRegistry_DuplicateOption_ReturnsUsageWithoutReadingFixture()
    {
        var missingFixture = Path.Combine(_root, "missing-fixture");
        var registryOutput = Path.Combine(_root, "published-duplicate-option.json");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            [
                "publish-registry",
                "--fixture-root", missingFixture,
                "--fixture-root", missingFixture,
                "--registry-id", "production-fixtures",
                "--registry-version", "v1",
                "--suite-id", "production-smoke",
                "--suite-version", "v1",
                "--output", registryOutput
            ],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.UsageErrorExitCode, exitCode);
        Assert.Contains("may only be specified once", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(registryOutput));
    }

    [Fact]
    public async Task PublishRegistry_OutputInsideFixtureRoot_ReturnsThreeWithoutMutation()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var registryOutput = Path.Combine(fixture.FixtureRoot, "registry.json");

        var result = await RunPublishRegistryAsync(fixture.FixtureRoot, registryOutput, json: false);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, result.ExitCode);
        Assert.Contains("outside the immutable fixture root", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(registryOutput));
    }

    [Fact]
    public async Task PublishRegistry_ExistingOutput_IsPreservedAndReturnsFive()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var registryOutput = Path.Combine(_root, "existing-published-registry.json");
        var sentinel = Encoding.UTF8.GetBytes("reviewed-registry-sentinel");
        await File.WriteAllBytesAsync(registryOutput, sentinel);

        var result = await RunPublishRegistryAsync(fixture.FixtureRoot, registryOutput, json: false);

        Assert.Equal(EvaluationCommand.ReadWriteFailureExitCode, result.ExitCode);
        Assert.Contains("already exists", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(registryOutput));
    }

    [Fact]
    public async Task FixtureRegistryPublisher_ContentDriftBetweenStableReads_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var registryOutput = Path.Combine(_root, "content-drift-registry.json");
        var mutated = false;

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationFixtureRegistryPublisher.PublishAsync(
                fixture.FixtureRoot,
                "production-fixtures",
                "v1",
                "production-smoke",
                "v1",
                registryOutput,
                CancellationToken.None,
                beforeStableReread: async (path, cancellationToken) =>
                {
                    if (mutated) return;
                    mutated = true;
                    await File.AppendAllTextAsync(path, "changed-between-reads", cancellationToken);
                }));

        Assert.Contains("changed during stable verification", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(registryOutput));
    }

    [Fact]
    public async Task FixtureRegistryPublisher_RootIdentityReplacementWithSameFiles_IsRejected()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var registryOutput = Path.Combine(_root, "root-replacement-registry.json");
        var displaced = fixture.FixtureRoot + ".publisher-displaced";

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationFixtureRegistryPublisher.PublishAsync(
                fixture.FixtureRoot,
                "production-fixtures",
                "v1",
                "production-smoke",
                "v1",
                registryOutput,
                CancellationToken.None,
                afterInitialDirectoryIdentityCapture: (path, _) =>
                {
                    Directory.Move(path, displaced);
                    Directory.CreateDirectory(path);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(displaced))
                    {
                        var destination = Path.Combine(path, Path.GetFileName(entry));
                        if (Directory.Exists(entry))
                            Directory.Move(entry, destination);
                        else
                            File.Move(entry, destination);
                    }
                    return ValueTask.CompletedTask;
                }));

        Assert.Contains("identity changed during fixture registry publication", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(registryOutput));
    }

    [Fact]
    public async Task FixtureRegistryPublisher_FileSetDriftBeforeMove_IsRejectedAndStagingIsRemoved()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var artifactDirectory = Path.Combine(_root, "publisher-artifacts");
        var registryOutput = Path.Combine(artifactDirectory, "file-set-drift-registry.json");

        var exception = await Assert.ThrowsAsync<EvaluationInputException>(() =>
            EvaluationFixtureRegistryPublisher.PublishAsync(
                fixture.FixtureRoot,
                "production-fixtures",
                "v1",
                "production-smoke",
                "v1",
                registryOutput,
                CancellationToken.None,
                beforePublish: async (_, _, cancellationToken) =>
                {
                    await File.WriteAllTextAsync(
                        Path.Combine(fixture.FixtureRoot, "late-fixture.txt"),
                        "late fixture",
                        cancellationToken);
                }));

        Assert.Contains("file set changed during registry publication", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(registryOutput));
        Assert.Empty(Directory.EnumerateFiles(artifactDirectory, ".coding-agent-evaluation-fixture-registry-*"));
    }

    [Fact]
    public async Task FixtureRegistryPublisher_OutputAppearingDuringPublication_IsPreserved()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var registryOutput = Path.Combine(_root, "raced-published-registry.json");
        var sentinel = Encoding.UTF8.GetBytes("concurrent-reviewed-registry");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EvaluationFixtureRegistryPublisher.PublishAsync(
                fixture.FixtureRoot,
                "production-fixtures",
                "v1",
                "production-smoke",
                "v1",
                registryOutput,
                CancellationToken.None,
                beforePublish: async (_, destination, cancellationToken) =>
                {
                    await File.WriteAllBytesAsync(destination, sentinel, cancellationToken);
                }));

        Assert.Contains("appeared during publication", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(registryOutput));
    }

    [Fact]
    public async Task PublishRegistry_HardLinkedFixtureFile_IsRejectedWhenSupported()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var fixtureFile = Path.Combine(fixture.FixtureRoot, "workspace", "input.txt");
        var alias = Path.Combine(_root, "publisher-hardlink-alias.txt");
        var hardLinkCreated = TryCreateHardLink(alias, fixtureFile);
        if (OperatingSystem.IsLinux())
            Assert.True(hardLinkCreated, "Protected Linux evaluation publisher tests require hardlink support.");
        if (!hardLinkCreated) return;

        var result = await RunPublishRegistryAsync(
            fixture.FixtureRoot,
            Path.Combine(_root, "hardlink-published-registry.json"),
            json: false);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, result.ExitCode);
        Assert.Contains("hard-linked", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunPublishRegistryAsync(
        string fixtureRoot,
        string outputPath,
        bool json)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var arguments = new List<string>
        {
            "publish-registry",
            "--fixture-root", fixtureRoot,
            "--registry-id", "production-fixtures",
            "--registry-version", "v1",
            "--suite-id", "production-smoke",
            "--suite-version", "v1",
            "--output", outputPath
        };
        if (json) arguments.Add("--json");
        var exitCode = await EvaluationCommand.RunAsync(
            arguments,
            output,
            error,
            CancellationToken.None);
        return (exitCode, output.ToString(), error.ToString());
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunGateAsync(Fixture fixture)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await EvaluationCommand.RunAsync(
            [
                "gate",
                "--jobs", fixture.Jobs,
                "--suite", fixture.Suite,
                "--fixture-root", fixture.FixtureRoot,
                "--fixture-registry", fixture.Registry,
                "--output", fixture.Evidence
            ],
            output,
            error,
            CancellationToken.None);
        return (exitCode, output.ToString(), error.ToString());
    }

    private static async Task<AgentEvaluationFixtureRegistry> ReadRegistryAsync(string path) =>
        JsonSerializer.Deserialize<AgentEvaluationFixtureRegistry>(await File.ReadAllTextAsync(path), JsonOptions)!;

    private static async Task WriteRegistryAsync(string path, AgentEvaluationFixtureRegistry registry)
    {
        var json = JsonSerializer.Serialize(registry, JsonOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false));
    }

    private static bool TryCreateHardLink(string linkPath, string existingPath)
    {
        if (OperatingSystem.IsWindows())
            return CreateHardLinkW(linkPath, existingPath, IntPtr.Zero);
        if (OperatingSystem.IsLinux())
            return link(existingPath, linkPath) == 0;
        return false;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);

    [DllImport("libc", SetLastError = true)]
    private static extern int link(string existingPath, string newPath);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task Gate_NullTaskDefinition_WritesInvalidEvidenceAndReturnsThree()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var suite = JsonSerializer.Deserialize<AgentEvaluationSuite>(await File.ReadAllTextAsync(fixture.Suite), JsonOptions)!;
        suite.Tasks = [null!];
        await File.WriteAllTextAsync(fixture.Suite, JsonSerializer.Serialize(suite, JsonOptions), new UTF8Encoding(false));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        var evidence = JsonSerializer.Deserialize<AgentEvaluationEvidence>(await File.ReadAllTextAsync(fixture.Evidence), JsonOptions);
        Assert.NotNull(evidence);
        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "null-task-definition");
    }

    [Fact]
    public async Task Gate_InvalidSuiteIdentity_WritesInvalidEvidenceAndReturnsThree()
    {
        var fixture = await CreateFixtureAsync(("build-task", "compile", true));
        var suite = JsonSerializer.Deserialize<AgentEvaluationSuite>(await File.ReadAllTextAsync(fixture.Suite), JsonOptions)!;
        var registry = JsonSerializer.Deserialize<AgentEvaluationFixtureRegistry>(await File.ReadAllTextAsync(fixture.Registry), JsonOptions)!;
        suite.SuiteId = "INVALID/suite";
        registry.SuiteId = suite.SuiteId;
        await File.WriteAllTextAsync(fixture.Suite, JsonSerializer.Serialize(suite, JsonOptions), new UTF8Encoding(false));
        var registryJson = JsonSerializer.Serialize(registry, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(fixture.Registry, registryJson, new UTF8Encoding(false));
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await EvaluationCommand.RunAsync(
            ["gate", "--jobs", fixture.Jobs, "--suite", fixture.Suite, "--fixture-root", fixture.FixtureRoot, "--fixture-registry", fixture.Registry, "--output", fixture.Evidence],
            output,
            error,
            CancellationToken.None);

        Assert.Equal(EvaluationCommand.InvalidInputExitCode, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        var evidence = JsonSerializer.Deserialize<AgentEvaluationEvidence>(await File.ReadAllTextAsync(fixture.Evidence), JsonOptions);
        Assert.NotNull(evidence);
        Assert.False(evidence.InputValid);
        Assert.Contains(evidence.InputIssues, issue => issue.Code == "invalid-suite-id");
    }

    private async Task<Fixture> CreateFixtureAsync(params (string Id, string Task, bool Success)[] tasks)
    {
        var jobsDirectory = Path.Combine(_root, "jobs");
        var artifactDirectory = Path.Combine(_root, "artifacts");
        var fixtureRoot = Path.Combine(_root, "fixtures");
        var fixtureFile = Path.Combine(fixtureRoot, "workspace", "input.txt");
        Directory.CreateDirectory(jobsDirectory);
        Directory.CreateDirectory(artifactDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(fixtureFile)!);
        var fixtureBytes = Encoding.UTF8.GetBytes("private benchmark fixture");
        await File.WriteAllBytesAsync(fixtureFile, fixtureBytes);
        var fixtureEntry = new AgentEvaluationFixtureEntry
        {
            Path = "workspace/input.txt",
            Kind = "file",
            Length = fixtureBytes.Length,
            Sha256 = "sha256:" + Convert.ToHexString(SHA256.HashData(fixtureBytes)).ToLowerInvariant()
        };
        var fixtureDigest = AgentEvaluationContract.ComputeFixtureSetDigest([fixtureEntry]);
        var suite = new AgentEvaluationSuite
        {
            SchemaVersion = AgentEvaluationContract.SuiteSchemaVersion,
            SuiteId = "production-smoke",
            SuiteVersion = "v1",
            FixtureDigest = fixtureDigest,
            Tasks = tasks.Select(task => new AgentEvaluationTaskDefinition
            {
                TaskId = task.Id,
                RequestTask = task.Task,
                RequestTaskSha256 = AgentEvaluationContract.ComputeTaskDigest(task.Task)
            }).ToList(),
            Thresholds = new AgentEvaluationThresholds
            {
                MinimumSuccessRate = 1,
                MinimumValidationPassRate = 1,
                MaximumP95DurationSeconds = 60,
                MaximumAverageLlmCalls = 10,
                MaximumAverageReviewIterations = 3,
                MaximumAverageBuildFixIterations = 2,
                MaximumDeterministicFallbackRate = 0.5
            }
        };
        var suitePath = Path.Combine(_root, "suite.json");
        await File.WriteAllTextAsync(suitePath, JsonSerializer.Serialize(suite, JsonOptions), new UTF8Encoding(false));
        var registry = new AgentEvaluationFixtureRegistry
        {
            SchemaVersion = AgentEvaluationContract.FixtureRegistrySchemaVersion,
            RegistryId = "production-fixtures",
            RegistryVersion = "v1",
            SuiteId = suite.SuiteId,
            SuiteVersion = suite.SuiteVersion,
            TotalFiles = 1,
            TotalBytes = fixtureBytes.Length,
            FixtureDigest = fixtureDigest,
            Fixtures = [fixtureEntry]
        };
        var registryPath = Path.Combine(_root, "fixture-registry.json");
        var registryJson = JsonSerializer.Serialize(registry, JsonOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(registryPath, registryJson, new UTF8Encoding(false));

        foreach (var task in tasks)
        {
            var job = CreateJob(task.Task, task.Success);
            job.Request.SourceIdentity = AgentEvaluationContract.BuildBenchmarkSourceIdentity(
                suite.SuiteId,
                suite.SuiteVersion,
                task.Id,
                suite.FixtureDigest);
            var snapshot = JsonSerializer.Serialize(new { job, events = Array.Empty<object>(), idempotency = (object?)null }, JsonOptions);
            await File.WriteAllTextAsync(Path.Combine(jobsDirectory, $"{job.JobId:N}.json"), snapshot, new UTF8Encoding(false));
        }

        return new Fixture(
            jobsDirectory,
            suitePath,
            fixtureRoot,
            registryPath,
            Path.Combine(artifactDirectory, "evidence.json"));
    }

    private static AgentRunJob CreateJob(string task, bool success)
    {
        var started = DateTimeOffset.Parse("2026-08-21T00:00:00Z");
        var status = success ? AgentRunStatus.Succeeded : AgentRunStatus.Failed;
        return new AgentRunJob
        {
            JobId = Guid.NewGuid(),
            Request = new AgentRunRequest { Task = task, ProjectPath = "/fixture" },
            Status = success ? AgentJobStatus.Succeeded : AgentJobStatus.Failed,
            RunStatus = status,
            StartedAt = started,
            CompletedAt = started.AddSeconds(10),
            Result = new AgentRunResult
            {
                Status = status,
                LlmCalls = 3,
                ReviewIterations = 1,
                Validation = success ? SuccessfulValidation() : new ValidationSummary()
            }
        };
    }

    private static ValidationSummary SuccessfulValidation()
    {
        static CommandResult Success() => new() { Status = CommandExecutionStatus.Succeeded };
        return new ValidationSummary { Restore = Success(), Build = Success(), Test = Success() };
    }

    private sealed record Fixture(string Jobs, string Suite, string FixtureRoot, string Registry, string Evidence);
}


