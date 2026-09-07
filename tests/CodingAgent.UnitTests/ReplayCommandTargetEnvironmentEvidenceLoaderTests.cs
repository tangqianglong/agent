using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;
using CodingAgent.ReplayContractPreflight;

namespace CodingAgent.UnitTests;

public sealed class ReplayCommandTargetEnvironmentEvidenceLoaderTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly DateTimeOffset NowUtc =
        new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly string TargetImageDigest = "sha256:" + new string('2', 64);
    private static readonly AgentWriterArtifactIdentity TargetWriterArtifact = new(
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        new string('a', 64));

    [Fact]
    public void Load_AcceptsSignedDigestPinnedDockerAttestationAndReturnsCanonicalFingerprint()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var manifest = LoadManifest();
            var descriptor = ValidDockerDescriptor(TargetImageDigest);
            var material = CreateMaterial(manifest, descriptor);
            var paths = WriteMaterial(directory, material);

            var context = ReplayCommandTargetEnvironmentEvidenceLoader.Load(
                paths.Evidence,
                material.AttestationSha256,
                paths.Signature,
                paths.TrustBundle,
                material.TrustBundleSha256,
                TargetImageDigest,
                minimumAttestationSequence: 1,
                minimumTrustBundleSequence: 1,
                manifest,
                TargetWriterArtifact,
                NowUtc);

            Assert.Equal(
                new AgentDeploymentRouteIdentity(
                    AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                    material.AttestationSha256),
                context.DeploymentRoute);
            Assert.Equal(
                CommandTargetEnvironmentContractProtocol.Create(descriptor),
                context.Fingerprint);
            Assert.True(CommandTargetEnvironmentContractProtocol.IsCurrent(context.Fingerprint));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("evidence", ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceFileNotFound)]
    [InlineData("signature", ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureFileNotFound)]
    [InlineData("trust", ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleFileNotFound)]
    public void Load_RejectsMissingAttestationFiles(
        string missing,
        ReplayCommandTargetEnvironmentEvidenceFailureCode expected)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var manifest = LoadManifest();
            var material = CreateMaterial(manifest);
            var paths = WriteMaterial(directory, material);
            File.Delete(missing switch
            {
                "evidence" => paths.Evidence,
                "signature" => paths.Signature,
                "trust" => paths.TrustBundle,
                _ => throw new InvalidOperationException()
            });

            var exception = Assert.Throws<ReplayCommandTargetEnvironmentEvidenceException>(
                () => Load(paths, material, manifest));

            Assert.Equal(expected, exception.FailureCode);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("evidence", ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidencePathNotAbsolute)]
    [InlineData("signature", ReplayCommandTargetEnvironmentEvidenceFailureCode.SignaturePathNotAbsolute)]
    [InlineData("trust", ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundlePathNotAbsolute)]
    public void Load_RejectsRelativeAttestationPathsBeforeReading(
        string mutation,
        ReplayCommandTargetEnvironmentEvidenceFailureCode expected)
    {
        var manifest = LoadManifest();
        var material = CreateMaterial(manifest);
        var absolute = Path.GetFullPath("not-read.json");

        var exception = Assert.Throws<ReplayCommandTargetEnvironmentEvidenceException>(
            () => ReplayCommandTargetEnvironmentEvidenceLoader.Load(
                mutation == "evidence" ? "relative-evidence.json" : absolute,
                material.AttestationSha256,
                mutation == "signature" ? "relative-signature.json" : absolute,
                mutation == "trust" ? "relative-trust.json" : absolute,
                material.TrustBundleSha256,
                TargetImageDigest,
                1,
                1,
                manifest,
                TargetWriterArtifact,
                NowUtc));

        Assert.Equal(expected, exception.FailureCode);
        Assert.DoesNotContain("relative", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsNonCanonicalEvidenceDigestPinBeforeReadingFile()
    {
        var material = CreateMaterial(LoadManifest());
        var secretPath = Path.GetFullPath("sensitive-target-environment.json");

        var exception = Assert.Throws<ReplayCommandTargetEnvironmentEvidenceException>(
            () => ReplayCommandTargetEnvironmentEvidenceLoader.Load(
                secretPath,
                new string('A', 64),
                secretPath,
                secretPath,
                material.TrustBundleSha256,
                TargetImageDigest,
                1,
                1,
                LoadManifest(),
                TargetWriterArtifact,
                NowUtc));

        Assert.Equal(
            ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceDigestPinInvalid,
            exception.FailureCode);
        Assert.DoesNotContain(secretPath, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsRawByteEvidenceDigestMismatch()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var manifest = LoadManifest();
            var material = CreateMaterial(manifest);
            var paths = WriteMaterial(directory, material);

            var exception = Assert.Throws<ReplayCommandTargetEnvironmentEvidenceException>(
                () => ReplayCommandTargetEnvironmentEvidenceLoader.Load(
                    paths.Evidence,
                    new string('f', 64),
                    paths.Signature,
                    paths.TrustBundle,
                    material.TrustBundleSha256,
                    TargetImageDigest,
                    1,
                    1,
                    manifest,
                    TargetWriterArtifact,
                    NowUtc));

            Assert.Equal(
                ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceDigestMismatch,
                exception.FailureCode);
            Assert.DoesNotContain(paths.Evidence, exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(new string('f', 64), exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("evidence", ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceChangedDuringRead)]
    [InlineData("signature", ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureChangedDuringRead)]
    [InlineData("trust", ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleChangedDuringRead)]
    public void Load_RejectsAnyAttestationFileChangedBetweenBoundedReads(
        string mutation,
        ReplayCommandTargetEnvironmentEvidenceFailureCode expected)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var manifest = LoadManifest();
            var material = CreateMaterial(manifest);
            var paths = WriteMaterial(directory, material);
            var readCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var exception = Assert.Throws<ReplayCommandTargetEnvironmentEvidenceException>(
                () => ReplayCommandTargetEnvironmentEvidenceLoader.Load(
                    paths.Evidence,
                    material.AttestationSha256,
                    paths.Signature,
                    paths.TrustBundle,
                    material.TrustBundleSha256,
                    TargetImageDigest,
                    1,
                    1,
                    manifest,
                    TargetWriterArtifact,
                    NowUtc,
                    (path, _) =>
                    {
                        readCounts.TryGetValue(path, out var count);
                        readCounts[path] = count + 1;
                        var bytes = File.ReadAllBytes(path);
                        var target = mutation switch
                        {
                            "evidence" => paths.Evidence,
                            "signature" => paths.Signature,
                            "trust" => paths.TrustBundle,
                            _ => throw new InvalidOperationException()
                        };
                        return string.Equals(path, target, StringComparison.OrdinalIgnoreCase) && count == 1
                            ? bytes.Concat(new byte[] { 0x20 }).ToArray()
                            : bytes;
                    }));

            Assert.Equal(expected, exception.FailureCode);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Load_RejectsReparsePointEvidenceFileWhenPlatformAllowsCreatingIt()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var manifest = LoadManifest();
            var material = CreateMaterial(manifest);
            var paths = WriteMaterial(directory, material);
            var link = Path.Combine(directory, "evidence-link.json");
            try
            {
                File.CreateSymbolicLink(link, paths.Evidence);
            }
            catch (Exception linkException) when (
                linkException is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return;
            }

            var exception = Assert.Throws<ReplayCommandTargetEnvironmentEvidenceException>(
                () => ReplayCommandTargetEnvironmentEvidenceLoader.Load(
                    link,
                    material.AttestationSha256,
                    paths.Signature,
                    paths.TrustBundle,
                    material.TrustBundleSha256,
                    TargetImageDigest,
                    1,
                    1,
                    manifest,
                    TargetWriterArtifact,
                    NowUtc));

            Assert.Equal(
                ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceReparsePoint,
                exception.FailureCode);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ParseAndValidate_RejectsDuplicateProperty()
    {
        var manifest = LoadManifest();
        var material = CreateMaterial(manifest);
        var json = Encoding.UTF8.GetString(material.AttestationBytes);
        var duplicate = Encoding.UTF8.GetBytes(
            "{\"schemaVersion\":2," + json[1..]);

        AssertFailure(
            duplicate,
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.DuplicateJsonProperty);
    }

    [Fact]
    public void ParseAndValidate_RejectsUnknownNestedProperty()
    {
        var manifest = LoadManifest();
        var material = CreateMaterial(manifest);
        var root = JsonNode.Parse(material.AttestationBytes)!.AsObject();
        root["descriptor"]!["docker"]!["secretToken"] = "secret-token";

        AssertFailure(
            Serialize(root),
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.UnknownJsonProperty);
    }

    [Fact]
    public void ParseAndValidate_RejectsMissingRequiredProperty()
    {
        var manifest = LoadManifest();
        var material = CreateMaterial(manifest);
        var root = JsonNode.Parse(material.AttestationBytes)!.AsObject();
        root.Remove("attestationSequence");

        AssertFailure(
            Serialize(root),
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.InvalidEvidence);
    }

    [Fact]
    public void ParseAndValidate_RejectsInvalidUtf8()
    {
        var manifest = LoadManifest();
        var material = CreateMaterial(manifest);
        AssertFailure(
            [0xFF],
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.InvalidUtf8Json);
    }

    [Fact]
    public void ParseAndValidate_RejectsUnsignedRawByteMutation()
    {
        var manifest = LoadManifest();
        var material = CreateMaterial(manifest);
        var changed = material.AttestationBytes.Concat(new byte[] { 0x0A }).ToArray();

        var exception = AssertFailure(
            changed,
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.AttestationTrustRejected);

        Assert.Equal(
            CommandTargetEnvironmentAttestationTrustFailureCode.SignatureInvalid,
            exception.TrustFailureCode);
    }

    [Fact]
    public void ParseAndValidate_RejectsTrustBundleDigestMismatchBeforeParsing()
    {
        var manifest = LoadManifest();
        var material = CreateMaterial(manifest) with { TrustBundleBytes = "not-json"u8.ToArray() };

        var exception = AssertFailure(
            material.AttestationBytes,
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.AttestationTrustRejected);

        Assert.Equal(
            CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleDigestMismatch,
            exception.TrustFailureCode);
    }

    [Fact]
    public void ParseAndValidate_RejectsManifestBindingMismatch()
    {
        var manifest = LoadManifest();
        var attestation = ValidAttestation(
            manifest,
            replayManifestSha256: new string('f', 64));
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);

        AssertFailure(
            material.AttestationBytes,
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.ReplayManifestMismatch);
    }

    [Fact]
    public void ParseAndValidate_RejectsTargetWriterArtifactBindingMismatch()
    {
        var manifest = LoadManifest();
        var attestation = ValidAttestation(
            manifest,
            targetWriterArtifactSha256: new string('f', 64));
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);

        AssertFailure(
            material.AttestationBytes,
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetWriterArtifactMismatch);
    }

    [Fact]
    public void ParseAndValidate_RejectsExternalTargetImageMismatch()
    {
        var manifest = LoadManifest();
        var material = CreateMaterial(manifest);

        var exception = AssertFailure(
            material.AttestationBytes,
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetImageMismatch,
            expectedTargetImageDigest: "sha256:" + new string('9', 64));

        Assert.Equal(
            CommandTargetEnvironmentAttestationTrustFailureCode.TargetImageMismatch,
            exception.TrustFailureCode);
    }

    [Fact]
    public void ParseAndValidate_RejectsSignedSubjectToDescriptorImageMismatch()
    {
        var manifest = LoadManifest();
        var descriptor = ValidDockerDescriptor("sha256:" + new string('8', 64));
        var attestation = ValidAttestation(manifest, descriptor: descriptor);
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);

        AssertFailure(
            material.AttestationBytes,
            material,
            manifest,
            ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetImageMismatch);
    }

    [Theory]
    [InlineData("mutable-image")]
    [InlineData("invalid-daemon-hash")]
    [InlineData("host-network")]
    [InlineData("writable-root")]
    public void ParseAndValidate_RejectsUnsafeDockerDescriptor(string mutation)
    {
        var manifest = LoadManifest();
        var root = JsonNode.Parse(CreateMaterial(manifest).AttestationBytes)!.AsObject();
        var docker = root["descriptor"]!["docker"]!;
        switch (mutation)
        {
            case "mutable-image":
                docker["dockerImage"] = "mcr.microsoft.com/dotnet/sdk:10.0";
                break;
            case "invalid-daemon-hash":
                docker["dockerExpectedDaemonIdSha256"] = new string('G', 64);
                break;
            case "host-network":
                docker["networkMode"] = "host";
                break;
            case "writable-root":
                docker["readOnlyRootFileSystem"] = false;
                break;
            default:
                throw new InvalidOperationException();
        }
        var bytes = Serialize(root);
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(bytes, NowUtc);

        AssertFailure(
            bytes,
            material,
            manifest,
            mutation == "mutable-image"
                ? ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetImageMismatch
                : ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetDescriptorRejected);
    }

    private static ReplayCommandTargetEnvironmentEvidenceContext Load(
        MaterialPaths paths,
        SignedTargetEnvironmentAttestationMaterial material,
        ReplayContractManifestEnvelope manifest) =>
        ReplayCommandTargetEnvironmentEvidenceLoader.Load(
            paths.Evidence,
            material.AttestationSha256,
            paths.Signature,
            paths.TrustBundle,
            material.TrustBundleSha256,
            TargetImageDigest,
            1,
            1,
            manifest,
            TargetWriterArtifact,
            NowUtc);

    private static ReplayCommandTargetEnvironmentEvidenceException AssertFailure(
        byte[] evidenceBytes,
        SignedTargetEnvironmentAttestationMaterial material,
        ReplayContractManifestEnvelope manifest,
        ReplayCommandTargetEnvironmentEvidenceFailureCode expected,
        string? expectedTargetImageDigest = null)
    {
        var exception = Assert.Throws<ReplayCommandTargetEnvironmentEvidenceException>(
            () => ReplayCommandTargetEnvironmentEvidenceLoader.ParseAndValidate(
                evidenceBytes,
                material.SignatureEnvelopeBytes,
                material.TrustBundleBytes,
                material.TrustBundleSha256,
                expectedTargetImageDigest ?? TargetImageDigest,
                1,
                1,
                manifest,
                TargetWriterArtifact,
                NowUtc));

        Assert.Equal(expected, exception.FailureCode);
        Assert.DoesNotContain("secret-token", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("mcr.microsoft.com", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(material.KeyId, exception.Message, StringComparison.Ordinal);
        return exception;
    }

    private static SignedTargetEnvironmentAttestationMaterial CreateMaterial(
        ReplayContractManifestEnvelope manifest,
        CommandTargetEnvironmentDescriptor? descriptor = null) =>
        TargetEnvironmentAttestationTrustTestFixture.Create(
            ValidAttestation(manifest, descriptor: descriptor),
            NowUtc);

    private static CommandTargetEnvironmentAttestation ValidAttestation(
        ReplayContractManifestEnvelope manifest,
        string? targetWriterArtifactSha256 = null,
        string? replayManifestSha256 = null,
        CommandTargetEnvironmentDescriptor? descriptor = null) => new(
        ReplayCommandTargetEnvironmentEvidenceLoader.CurrentSchemaVersion,
        Guid.Parse("11111111-2222-3333-4444-555555555555"),
        3,
        NowUtc.AddMinutes(-5),
        NowUtc.AddHours(1),
        TargetImageDigest,
        TargetWriterArtifact.SchemaVersion,
        targetWriterArtifactSha256 ?? TargetWriterArtifact.Sha256,
        replayManifestSha256 ?? manifest.Sha256,
        descriptor ?? ValidDockerDescriptor(TargetImageDigest));

    private static MaterialPaths WriteMaterial(
        string directory,
        SignedTargetEnvironmentAttestationMaterial material)
    {
        var paths = new MaterialPaths(
            Path.Combine(directory, "target-environment-attestation.json"),
            Path.Combine(directory, "target-environment-attestation-signature.json"),
            Path.Combine(directory, "target-environment-attestation-trust-bundle.json"));
        File.WriteAllBytes(paths.Evidence, material.AttestationBytes);
        File.WriteAllBytes(paths.Signature, material.SignatureEnvelopeBytes);
        File.WriteAllBytes(paths.TrustBundle, material.TrustBundleBytes);
        return paths;
    }

    private static byte[] Serialize(JsonNode node) =>
        JsonSerializer.SerializeToUtf8Bytes(node, JsonOptions);

    private static CommandTargetEnvironmentDescriptor ValidDockerDescriptor(string imageDigest) => new(
        CommandTargetEnvironmentContractProtocol.DescriptorContractId,
        DurableCommandExecutionContractProtocol.DockerBackend,
        DurableCommandExecutionContractProtocol.RoutingContractId,
        300,
        16_384,
        CommandTargetEnvironmentTestFixture.ValidDockerHostDescriptor(),
        new CommandTargetDockerEnvironmentDescriptor(
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            DurableCommandExecutionContractProtocol.DockerBackendContractId,
            DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
            DurableCommandExecutionContractProtocol.DockerCaptureContractId,
            "explicit-mtls",
            "docker",
            new string('1', 64),
            new string('9', 64),
            123_456,
            new string('4', 64),
            new string('5', 64),
            new string('6', 64),
            new string('7', 64),
            new string('a', 64),
            1,
            new string('b', 64),
            1,
            new string('c', 64),
            new string('d', 64),
            new string('e', 64),
            new string('f', 64),
            new string('8', 64),
            true,
            true,
            "mcr.microsoft.com/dotnet/sdk@" + imageDigest,
            "production-agent-01",
            new string('3', 64),
            "/workspace",
            "/home/app",
            "1654:1654",
            "none",
            "none",
            "never",
            "local",
            2,
            1,
            2m,
            2_147_483_648,
            256,
            536_870_912,
            true,
            CommandCaptureContract.Schema,
            CommandCaptureContract.ArtifactDirectory));

    private static ReplayContractManifestEnvelope LoadManifest() =>
        ReplayContractManifestLoader.Load(File.ReadAllBytes(RepositoryTestPaths.GetReviewedReplayContractManifest()));

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-target-attestation",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record MaterialPaths(string Evidence, string Signature, string TrustBundle);
}
