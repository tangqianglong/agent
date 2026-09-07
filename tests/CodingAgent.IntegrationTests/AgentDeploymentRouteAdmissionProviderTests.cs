using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;

namespace CodingAgent.IntegrationTests;

public sealed class AgentDeploymentRouteAdmissionProviderTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly DateTimeOffset NowUtc =
        new(2026, 8, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly string TargetImageDigest = "sha256:" + new string('2', 64);
    private static readonly byte[] ReplayManifestBytes =
        Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"contractId\":\"test-replay-manifest\"}");
    private static readonly string ReplayManifestSha256 = Hash(ReplayManifestBytes);
    private static readonly AgentWriterArtifactIdentity TargetWriterArtifact = new(
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        new string('a', 64));

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "CodingAgent",
        "deployment-route-admission-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void Load_DevelopmentTopologyRequiresAndAcceptsExplicitCanonicalRoute()
    {
        var expected = new AgentDeploymentRouteIdentity(
            AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
            new string('d', 64));

        var admitted = Load(
            new AgentDeploymentRouteOptions { DevelopmentRouteSha256 = expected.Sha256 },
            requireSignedAttestation: false);

        Assert.Equal(expected, admitted.DeploymentRoute);
        Assert.Null(admitted.TargetEnvironment);
        Assert.False(admitted.SignedAttestationAdmitted);
    }

    [Fact]
    public void Load_RequiredSignedRouteRejectsMissingConfiguration()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => Load(new AgentDeploymentRouteOptions(), requireSignedAttestation: true));

        Assert.Contains("required for SQL or Production", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsPartialSignedConfigurationBeforeReadingFiles()
    {
        var options = new AgentDeploymentRouteOptions
        {
            EvidencePath = Path.Combine(_directory, "evidence.json")
        };

        var exception = Assert.Throws<InvalidOperationException>(
            () => Load(options, requireSignedAttestation: true));

        Assert.Contains("must be configured together", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsDevelopmentRouteCombinedWithSignedAttestation()
    {
        var material = WriteMaterial(CreateMaterial());
        material.Options.DevelopmentRouteSha256 = new string('d', 64);

        var exception = Assert.Throws<InvalidOperationException>(
            () => Load(material.Options, requireSignedAttestation: true));

        Assert.Contains("cannot be configured together", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_ValidSignedEvidenceReturnsExactEvidenceByteRoute()
    {
        var material = WriteMaterial(CreateMaterial());

        var admitted = Load(material.Options, requireSignedAttestation: true);

        Assert.Equal(
            new AgentDeploymentRouteIdentity(
                AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                material.Signed.AttestationSha256),
            admitted.DeploymentRoute);
        Assert.Equal(
            CommandTargetEnvironmentContractProtocol.Create(ValidDockerDescriptor()),
            admitted.TargetEnvironment);
        Assert.True(admitted.SignedAttestationAdmitted);
    }

    [Fact]
    public void Load_RejectsEvidenceThatChangesBetweenStableReads()
    {
        var material = WriteMaterial(CreateMaterial());
        var evidenceReads = 0;

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Load(
                material.Options,
                requireSignedAttestation: true,
                validateWorkerTarget: false,
                readOnce: (path, _) =>
                {
                    if (!string.Equals(path, material.Options.EvidencePath, StringComparison.Ordinal))
                        return File.ReadAllBytes(path);
                    evidenceReads++;
                    return evidenceReads == 1
                        ? material.Signed.AttestationBytes
                        : [.. material.Signed.AttestationBytes, (byte)' '];
                }));

        Assert.Equal(2, evidenceReads);
        Assert.Contains("evidence changed while it was read", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(material.Signed.AttestationSha256, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsReplayManifestThatChangesBetweenStableReads()
    {
        var material = WriteMaterial(CreateMaterial());
        var manifestReads = 0;

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Load(
                material.Options,
                requireSignedAttestation: true,
                validateWorkerTarget: false,
                readOnce: (path, _) =>
                {
                    if (!string.Equals(
                            path,
                            material.Options.ReplayManifestPath,
                            StringComparison.Ordinal))
                    {
                        return File.ReadAllBytes(path);
                    }
                    manifestReads++;
                    return manifestReads == 1
                        ? ReplayManifestBytes
                        : [.. ReplayManifestBytes, (byte)' '];
                }));

        Assert.Equal(2, manifestReads);
        Assert.Contains(
            "replay manifest changed while it was read",
            exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(ReplayManifestSha256, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsReplayManifestDigestMismatchWithoutLeakingDigestOrPath()
    {
        var material = WriteMaterial(CreateMaterial());
        material.Options.ReplayManifestSha256 = new string('c', 64);

        var exception = Assert.Throws<InvalidOperationException>(
            () => Load(material.Options, requireSignedAttestation: true));

        Assert.Contains("did not match its configured digest pin", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(material.Options.ReplayManifestPath, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(ReplayManifestSha256, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(material.Options.ReplayManifestSha256, exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Load_RejectsEvidencePathThatIsAReparsePoint()
    {
        var material = WriteMaterial(CreateMaterial());
        var targetPath = material.Options.EvidencePath;
        var linkPath = Path.Combine(_directory, "evidence-link.json");
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (Exception creationException) when (
            creationException is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }
        material.Options.EvidencePath = linkPath;

        var exception = Assert.Throws<InvalidOperationException>(
            () => Load(material.Options, requireSignedAttestation: true));

        Assert.Contains("cannot be a reparse point", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_WorkerRejectsLocalTargetFingerprintMismatch()
    {
        var material = WriteMaterial(CreateMaterial());

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Load(
                material.Options,
                requireSignedAttestation: true,
                validateWorkerTarget: true));

        Assert.Contains("does not exactly match", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(material.Signed.AttestationSha256, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TargetImageDigest, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_WorkerRejectsHostExecutableIdentityFailureDuringRouteAdmission()
    {
        var material = WriteMaterial(CreateMaterial());

        var exception = Assert.Throws<InvalidOperationException>(() =>
            AgentDeploymentRouteAdmissionProvider.Load(
                material.Options,
                requireSignedAttestation: true,
                validateWorkerTarget: true,
                TargetWriterArtifact,
                new ThrowingTargetFingerprintProvider(),
                NowUtc));

        Assert.Contains(
            "could not compute its local command target",
            exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(TargetImageDigest, exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Load_AttestationFailureDoesNotLeakEvidenceImageOrKeyIdentity()
    {
        const string secret = "super-secret-target-evidence";
        var root = JsonNode.Parse(CreateAttestationBytes())!.AsObject();
        root["descriptor"]!["docker"]!["secretToken"] = secret;
        var signed = CreateSignedMaterial(JsonSerializer.SerializeToUtf8Bytes(root, JsonOptions));
        var material = WriteMaterial(signed);

        var exception = Assert.Throws<InvalidOperationException>(
            () => Load(material.Options, requireSignedAttestation: true));

        Assert.Contains("attestation was rejected", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TargetImageDigest, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(signed.KeyId, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TargetWriterArtifact.Sha256, exception.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory)) return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(_directory, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0) continue;
            if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                Directory.Delete(entry);
            else
                File.Delete(entry);
        }
        Directory.Delete(_directory, recursive: true);
    }

    private static AgentDeploymentRouteAdmissionContext Load(
        AgentDeploymentRouteOptions options,
        bool requireSignedAttestation,
        bool validateWorkerTarget = false,
        Func<string, int, byte[]>? readOnce = null) =>
        readOnce is null
            ? AgentDeploymentRouteAdmissionProvider.Load(
                options,
                requireSignedAttestation,
                validateWorkerTarget,
                TargetWriterArtifact,
                new AgentExecutionOptions(),
                new AgentOptions(),
                NowUtc)
            : AgentDeploymentRouteAdmissionProvider.Load(
                options,
                requireSignedAttestation,
                validateWorkerTarget,
                TargetWriterArtifact,
                new AgentExecutionOptions(),
                new AgentOptions(),
                NowUtc,
                readOnce);

    private WrittenMaterial WriteMaterial(SignedMaterial signed)
    {
        Directory.CreateDirectory(_directory);
        var evidencePath = Path.Combine(_directory, "evidence.json");
        var signaturePath = Path.Combine(_directory, "signature.json");
        var trustBundlePath = Path.Combine(_directory, "trust-bundle.json");
        var replayManifestPath = Path.Combine(_directory, "replay-manifest.json");
        File.WriteAllBytes(evidencePath, signed.AttestationBytes);
        File.WriteAllBytes(signaturePath, signed.SignatureEnvelopeBytes);
        File.WriteAllBytes(trustBundlePath, signed.TrustBundleBytes);
        File.WriteAllBytes(replayManifestPath, ReplayManifestBytes);
        return new WrittenMaterial(
            signed,
            new AgentDeploymentRouteOptions
            {
                EvidencePath = evidencePath,
                EvidenceSha256 = signed.AttestationSha256,
                SignaturePath = signaturePath,
                TrustBundlePath = trustBundlePath,
                TrustBundleSha256 = signed.TrustBundleSha256,
                TargetImageDigest = TargetImageDigest,
                MinimumAttestationSequence = 1,
                MinimumTrustBundleSequence = 1,
                ReplayManifestPath = replayManifestPath,
                ReplayManifestSha256 = ReplayManifestSha256
            });
    }

    private static SignedMaterial CreateMaterial() =>
        CreateSignedMaterial(CreateAttestationBytes());

    private static byte[] CreateAttestationBytes() =>
        JsonSerializer.SerializeToUtf8Bytes(
            new CommandTargetEnvironmentAttestation(
                CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion,
                Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                3,
                NowUtc.AddMinutes(-5),
                NowUtc.AddHours(1),
                TargetImageDigest,
                TargetWriterArtifact.SchemaVersion,
                TargetWriterArtifact.Sha256,
                ReplayManifestSha256,
                ValidDockerDescriptor()),
            JsonOptions);

    private static SignedMaterial CreateSignedMaterial(byte[] exactAttestationBytes)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = CommandTargetEnvironmentAttestationSignatureProtocol.ComputeKeyId(publicKey);
        var signature = key.SignData(
            CommandTargetEnvironmentAttestationSignatureProtocol.CreateSignatureInput(
                exactAttestationBytes,
                keyId),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var signatureEnvelope = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion":"{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentSignatureEnvelopeSchemaVersion}}",
              "attestationSchemaVersion":{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion}},
              "algorithm":"{{CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm}}",
              "keyId":"{{keyId}}",
              "signatureBase64":"{{Convert.ToBase64String(signature)}}"
            }
            """);
        var trustBundle = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion":"{{CommandTargetEnvironmentAttestationSignatureProtocol.CurrentTrustBundleSchemaVersion}}",
              "bundleSequence":1,
              "minimumAttestationSequence":1,
              "validFromUtc":"{{NowUtc.AddDays(-30):O}}",
              "validUntilUtc":"{{NowUtc.AddDays(30):O}}",
              "keys":[
                {
                  "keyId":"{{keyId}}",
                  "algorithm":"{{CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm}}",
                  "publicKeySubjectPublicKeyInfoBase64":"{{Convert.ToBase64String(publicKey)}}",
                  "validFromUtc":"{{NowUtc.AddDays(-10):O}}",
                  "validUntilUtc":"{{NowUtc.AddDays(10):O}}",
                  "revokedAtUtc":null
                }
              ],
              "revokedAttestationIds":[]
            }
            """);
        return new SignedMaterial(
            exactAttestationBytes,
            Hash(exactAttestationBytes),
            signatureEnvelope,
            trustBundle,
            Hash(trustBundle),
            keyId);
    }

    private static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static CommandTargetEnvironmentDescriptor ValidDockerDescriptor() => new(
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
            "mcr.microsoft.com/dotnet/sdk@" + TargetImageDigest,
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

    private sealed record SignedMaterial(
        byte[] AttestationBytes,
        string AttestationSha256,
        byte[] SignatureEnvelopeBytes,
        byte[] TrustBundleBytes,
        string TrustBundleSha256,
        string KeyId);

    private sealed class ThrowingTargetFingerprintProvider
        : ICommandExecutionEnvironmentFingerprintProvider
    {
        public CommandExecutionEnvironmentFingerprint Compute(
            ShellCommand command,
            string workingDirectoryIdentity) =>
            throw new NotSupportedException();

        public CommandTargetEnvironmentFingerprint ComputeTarget() =>
            throw new DurableOperationIntegrityException(
                "Host executable identity verification failed for 'git'.");
    }

    private sealed record WrittenMaterial(
        SignedMaterial Signed,
        AgentDeploymentRouteOptions Options);
}

