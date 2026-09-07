using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;

namespace CodingAgent.UnitTests;

public sealed class CommandTargetEnvironmentDocumentAdmissionTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly DateTimeOffset NowUtc =
        new(2026, 8, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly string TargetImageDigest = "sha256:" + new string('2', 64);
    private static readonly string ReplayManifestSha256 = new('b', 64);
    private static readonly AgentWriterArtifactIdentity TargetWriterArtifact = new(
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        new string('a', 64));

    [Fact]
    public void Admit_AcceptsExactSignedDocumentAndReturnsContentAddressedRoute()
    {
        var descriptor = ValidDockerDescriptor();
        var material = CreateMaterial(descriptor: descriptor);

        var admitted = Admit(material);

        Assert.Equal(
            new AgentDeploymentRouteIdentity(
                AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                material.AttestationSha256),
            admitted.DeploymentRoute);
        Assert.Equal(
            CommandTargetEnvironmentContractProtocol.Create(descriptor),
            admitted.Fingerprint);
        Assert.True(AgentDeploymentRouteIdentityProtocol.IsValid(admitted.DeploymentRoute));
    }

    [Fact]
    public void Admit_RejectsEvidenceDigestMismatchBeforeTrustEvaluation()
    {
        var material = CreateMaterial();

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(material, expectedEvidenceSha256: new string('c', 64)));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.EvidenceDigestMismatch,
            exception.FailureCode);
        Assert.Null(exception.TrustFailureCode);
    }

    [Fact]
    public void Admit_RejectsDuplicatePropertyBeforeTrustEvaluation()
    {
        var material = CreateMaterial();
        var json = Encoding.UTF8.GetString(material.AttestationBytes);
        var duplicate = Encoding.UTF8.GetBytes(
            json.Replace(
                "\"schemaVersion\":2",
                "\"schemaVersion\":2,\"schemaVersion\":2",
                StringComparison.Ordinal));
        var signedDuplicate = TargetEnvironmentAttestationTrustTestFixture.Create(
            duplicate,
            NowUtc);

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(signedDuplicate));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.DuplicateJsonProperty,
            exception.FailureCode);
    }

    [Fact]
    public void Admit_RejectsUnknownNestedProperty()
    {
        var material = CreateMaterial();
        var root = JsonNode.Parse(material.AttestationBytes)!.AsObject();
        root["descriptor"]!["docker"]!["secretToken"] = "secret-token";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(root, JsonOptions);
        var signed = TargetEnvironmentAttestationTrustTestFixture.Create(bytes, NowUtc);

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(signed));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.UnknownJsonProperty,
            exception.FailureCode);
        Assert.DoesNotContain("secret-token", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Admit_RejectsHistoricalDockerExecutableDigestProperty()
    {
        var material = CreateMaterial();
        var root = JsonNode.Parse(material.AttestationBytes)!.AsObject();
        var docker = root["descriptor"]!["docker"]!.AsObject();
        docker.Remove("dockerExecutableName");
        docker.Remove("dockerExecutablePathSha256");
        docker.Remove("dockerExecutableContentSha256");
        docker.Remove("dockerExecutableLength");
        docker["dockerExecutableSha256"] = new string('1', 64);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(root, JsonOptions);
        var signed = TargetEnvironmentAttestationTrustTestFixture.Create(bytes, NowUtc);

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(signed));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.UnknownJsonProperty,
            exception.FailureCode);
        Assert.DoesNotContain(new string('1', 64), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Admit_RejectsNonCanonicalGuidText()
    {
        var material = CreateMaterial();
        var root = JsonNode.Parse(material.AttestationBytes)!.AsObject();
        root["attestationId"] = root["attestationId"]!.GetValue<string>().ToUpperInvariant();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(root, JsonOptions);
        var signed = TargetEnvironmentAttestationTrustTestFixture.Create(bytes, NowUtc);

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(signed));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence,
            exception.FailureCode);
    }

    [Fact]
    public void Admit_MapsDetachedSignatureFailureWithoutLeakingEvidence()
    {
        var material = CreateMaterial();
        var signature = JsonNode.Parse(material.SignatureEnvelopeBytes)!.AsObject();
        var value = signature["signatureBase64"]!.GetValue<string>();
        signature["signatureBase64"] = (value[0] == 'A' ? "B" : "A") + value[1..];
        var signatureBytes = JsonSerializer.SerializeToUtf8Bytes(signature, JsonOptions);

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(material, signatureBytes: signatureBytes));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.AttestationTrustRejected,
            exception.FailureCode);
        Assert.Equal(
            CommandTargetEnvironmentAttestationTrustFailureCode.SignatureInvalid,
            exception.TrustFailureCode);
        Assert.DoesNotContain(material.KeyId, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("mcr.microsoft.com", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Admit_RejectsWriterArtifactMismatch()
    {
        var material = CreateMaterial();

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(
                material,
                expectedWriterArtifact: new AgentWriterArtifactIdentity(
                    AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
                    new string('d', 64))));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.TargetWriterArtifactMismatch,
            exception.FailureCode);
    }

    [Fact]
    public void Admit_RejectsReviewedReplayManifestMismatch()
    {
        var material = CreateMaterial();

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(material, expectedReplayManifestSha256: new string('e', 64)));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.ReplayManifestMismatch,
            exception.FailureCode);
    }

    [Fact]
    public void Admit_RejectsDescriptorThatCannotProduceCanonicalFingerprint()
    {
        var descriptor = ValidDockerDescriptor() with
        {
            Docker = ValidDockerDescriptor().Docker! with
            {
                NetworkMode = "host"
            }
        };
        var material = CreateMaterial(descriptor: descriptor);

        var exception = Assert.Throws<CommandTargetEnvironmentDocumentException>(
            () => Admit(material));

        Assert.Equal(
            CommandTargetEnvironmentDocumentFailureCode.TargetDescriptorRejected,
            exception.FailureCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCDEF")]
    public void RouteIdentityProtocolRejectsNonCanonicalDigests(string? digest)
    {
        var identity = digest is null
            ? null
            : new AgentDeploymentRouteIdentity(
                AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                digest);

        Assert.False(AgentDeploymentRouteIdentityProtocol.IsValid(identity));
    }

    private static AdmittedCommandTargetEnvironment Admit(
        SignedTargetEnvironmentAttestationMaterial material,
        string? expectedEvidenceSha256 = null,
        byte[]? signatureBytes = null,
        AgentWriterArtifactIdentity? expectedWriterArtifact = null,
        string? expectedReplayManifestSha256 = null) =>
        CommandTargetEnvironmentDocumentAdmission.Admit(
            material.AttestationBytes,
            expectedEvidenceSha256 ?? material.AttestationSha256,
            signatureBytes ?? material.SignatureEnvelopeBytes,
            material.TrustBundleBytes,
            material.TrustBundleSha256,
            TargetImageDigest,
            minimumAttestationSequence: 1,
            minimumTrustBundleSequence: 1,
            expectedReplayManifestSha256 ?? ReplayManifestSha256,
            expectedWriterArtifact ?? TargetWriterArtifact,
            NowUtc);

    private static SignedTargetEnvironmentAttestationMaterial CreateMaterial(
        CommandTargetEnvironmentDescriptor? descriptor = null) =>
        TargetEnvironmentAttestationTrustTestFixture.Create(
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
                descriptor ?? ValidDockerDescriptor()),
            NowUtc);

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
}
