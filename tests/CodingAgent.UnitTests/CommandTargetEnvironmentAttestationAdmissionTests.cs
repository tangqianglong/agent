using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;

namespace CodingAgent.UnitTests;

public sealed class CommandTargetEnvironmentAttestationAdmissionTests
{
    private static readonly DateTimeOffset NowUtc =
        new(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly string TargetImageDigest = "sha256:" + new string('2', 64);

    [Fact]
    public void Verify_AcceptsDetachedP256SignatureAndExternalSequenceFloors()
    {
        var attestation = ValidAttestation(attestationSequence: 7);
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(
            attestation,
            NowUtc,
            bundleSequence: 9,
            minimumAttestationSequence: 5);

        CommandTargetEnvironmentAttestationAdmission.Verify(
            material.AttestationBytes,
            attestation,
            material.SignatureEnvelopeBytes,
            material.TrustBundleBytes,
            material.TrustBundleSha256,
            TargetImageDigest,
            minimumAttestationSequence: 6,
            minimumTrustBundleSequence: 8,
            NowUtc);
    }

    [Fact]
    public void Verify_BindsSignatureToExactRawAttestationBytes()
    {
        var attestation = ValidAttestation();
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);
        var changedBytes = material.AttestationBytes.Concat(new byte[] { 0x0A }).ToArray();

        AssertFailure(
            changedBytes,
            attestation,
            material,
            CommandTargetEnvironmentAttestationTrustFailureCode.SignatureInvalid);
    }

    [Fact]
    public void SignatureProtocol_IsDomainSeparatedFromWriterCompatibilityPolicy()
    {
        var payload = Encoding.UTF8.GetBytes("{\"schemaVersion\":2}");
        var keyId = new string('a', 64);

        var targetInput = CommandTargetEnvironmentAttestationSignatureProtocol.CreateSignatureInput(
            payload,
            keyId);
        var writerInput = AgentWriterArtifactCompatibilitySignatureProtocol.CreateSignatureInput(
            payload,
            keyId);

        Assert.NotEqual(targetInput, writerInput);
        Assert.Contains(
            Encoding.UTF8.GetBytes(
                CommandTargetEnvironmentAttestationSignatureProtocol.CurrentSignatureEnvelopeSchemaVersion),
            targetInput);
        Assert.DoesNotContain(
            Encoding.UTF8.GetBytes(
                AgentWriterArtifactCompatibilitySignatureProtocol.CurrentSignatureEnvelopeSchemaVersion),
            targetInput);
    }

    [Fact]
    public void Verify_RejectsTrustBundleDigestMismatchBeforeParsing()
    {
        var attestation = ValidAttestation();
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);

        AssertFailure(
            material.AttestationBytes,
            attestation,
            material with { TrustBundleBytes = "not-json"u8.ToArray() },
            CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleDigestMismatch);
    }

    [Theory]
    [InlineData("duplicate", CommandTargetEnvironmentAttestationTrustFailureCode.DuplicateSignatureProperty)]
    [InlineData("unknown", CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope)]
    [InlineData("algorithm", CommandTargetEnvironmentAttestationTrustFailureCode.UnsupportedSignatureAlgorithm)]
    [InlineData("schema", CommandTargetEnvironmentAttestationTrustFailureCode.InvalidSignatureEnvelope)]
    public void Verify_RejectsMalformedSignatureEnvelope(
        string mutation,
        CommandTargetEnvironmentAttestationTrustFailureCode expected)
    {
        var attestation = ValidAttestation();
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);
        var json = Encoding.UTF8.GetString(material.SignatureEnvelopeBytes);
        json = mutation switch
        {
            "duplicate" => InsertAfterOpeningBrace(
                json,
                "\"algorithm\":\"ecdsa-p256-sha256-p1363\","),
            "unknown" => InsertAfterOpeningBrace(json, "\"unknown\":true,"),
            "algorithm" => json.Replace(
                CommandTargetEnvironmentAttestationSignatureProtocol.Algorithm,
                "ecdsa-p384-sha384",
                StringComparison.Ordinal),
            "schema" => json.Replace(
                "\"attestationSchemaVersion\":2",
                "\"attestationSchemaVersion\":1",
                StringComparison.Ordinal),
            _ => throw new InvalidOperationException()
        };

        AssertFailure(
            material.AttestationBytes,
            attestation,
            material with { SignatureEnvelopeBytes = Encoding.UTF8.GetBytes(json) },
            expected);
    }

    [Theory]
    [InlineData("duplicate", CommandTargetEnvironmentAttestationTrustFailureCode.DuplicateTrustBundleProperty)]
    [InlineData("unknown", CommandTargetEnvironmentAttestationTrustFailureCode.InvalidTrustBundleJson)]
    [InlineData("bundle-floor", CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleSequenceBelowMinimum)]
    [InlineData("not-yet-valid", CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleNotYetValid)]
    [InlineData("expired", CommandTargetEnvironmentAttestationTrustFailureCode.TrustBundleExpired)]
    public void Verify_RejectsMalformedExpiredOrRolledBackTrustBundle(
        string mutation,
        CommandTargetEnvironmentAttestationTrustFailureCode expected)
    {
        var attestation = ValidAttestation();
        var material = mutation switch
        {
            "bundle-floor" => TargetEnvironmentAttestationTrustTestFixture.Create(
                attestation,
                NowUtc,
                bundleSequence: 2),
            "not-yet-valid" => TargetEnvironmentAttestationTrustTestFixture.Create(
                attestation,
                NowUtc,
                bundleValidFromUtc: NowUtc.AddMinutes(1),
                bundleValidUntilUtc: NowUtc.AddDays(1)),
            "expired" => TargetEnvironmentAttestationTrustTestFixture.Create(
                attestation,
                NowUtc,
                bundleValidFromUtc: NowUtc.AddDays(-2),
                bundleValidUntilUtc: NowUtc.AddMinutes(-1)),
            _ => TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc)
        };
        if (mutation is "duplicate" or "unknown")
        {
            var json = Encoding.UTF8.GetString(material.TrustBundleBytes);
            json = mutation == "duplicate"
                ? InsertAfterOpeningBrace(json, "\"bundleSequence\":1,")
                : InsertAfterOpeningBrace(json, "\"unknown\":true,");
            var bytes = Encoding.UTF8.GetBytes(json);
            material = material with
            {
                TrustBundleBytes = bytes,
                TrustBundleSha256 = TargetEnvironmentAttestationTrustTestFixture.Hash(bytes)
            };
        }

        AssertFailure(
            material.AttestationBytes,
            attestation,
            material,
            expected,
            minimumTrustBundleSequence: mutation == "bundle-floor" ? 3 : 1);
    }

    [Theory]
    [InlineData("future", CommandTargetEnvironmentAttestationTrustFailureCode.KeyNotYetValid)]
    [InlineData("expired", CommandTargetEnvironmentAttestationTrustFailureCode.KeyExpired)]
    [InlineData("revoked", CommandTargetEnvironmentAttestationTrustFailureCode.KeyRevoked)]
    public void Verify_EnforcesTrustedKeyValidityAndRevocation(
        string mutation,
        CommandTargetEnvironmentAttestationTrustFailureCode expected)
    {
        var attestation = ValidAttestation();
        var material = mutation switch
        {
            "future" => TargetEnvironmentAttestationTrustTestFixture.Create(
                attestation,
                NowUtc,
                keyValidFromUtc: NowUtc.AddMinutes(1),
                keyValidUntilUtc: NowUtc.AddDays(1)),
            "expired" => TargetEnvironmentAttestationTrustTestFixture.Create(
                attestation,
                NowUtc,
                keyValidFromUtc: NowUtc.AddDays(-2),
                keyValidUntilUtc: NowUtc.AddMinutes(-1)),
            "revoked" => TargetEnvironmentAttestationTrustTestFixture.Create(
                attestation,
                NowUtc,
                keyRevokedAtUtc: NowUtc),
            _ => throw new InvalidOperationException()
        };

        AssertFailure(material.AttestationBytes, attestation, material, expected);
    }

    [Fact]
    public void Verify_EnforcesAttestationRevocationAndBothSequenceFloors()
    {
        var attestation = ValidAttestation(attestationSequence: 4);
        var revoked = TargetEnvironmentAttestationTrustTestFixture.Create(
            attestation,
            NowUtc,
            revokedAttestationIds: [attestation.AttestationId]);
        AssertFailure(
            revoked.AttestationBytes,
            attestation,
            revoked,
            CommandTargetEnvironmentAttestationTrustFailureCode.AttestationRevoked);

        var externalFloor = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);
        AssertFailure(
            externalFloor.AttestationBytes,
            attestation,
            externalFloor,
            CommandTargetEnvironmentAttestationTrustFailureCode.AttestationSequenceBelowMinimum,
            minimumAttestationSequence: 5);

        var bundleFloor = TargetEnvironmentAttestationTrustTestFixture.Create(
            attestation,
            NowUtc,
            minimumAttestationSequence: 5);
        AssertFailure(
            bundleFloor.AttestationBytes,
            attestation,
            bundleFloor,
            CommandTargetEnvironmentAttestationTrustFailureCode.AttestationSequenceBelowMinimum);
    }

    [Theory]
    [InlineData("future", CommandTargetEnvironmentAttestationTrustFailureCode.AttestationNotYetValid)]
    [InlineData("expired", CommandTargetEnvironmentAttestationTrustFailureCode.AttestationExpired)]
    [InlineData("lifetime", CommandTargetEnvironmentAttestationTrustFailureCode.InvalidAttestation)]
    public void Verify_EnforcesAttestationValidityWindow(
        string mutation,
        CommandTargetEnvironmentAttestationTrustFailureCode expected)
    {
        var attestation = mutation switch
        {
            "future" => ValidAttestation(
                issuedAtUtc: NowUtc.AddMinutes(1),
                expiresAtUtc: NowUtc.AddHours(1)),
            "expired" => ValidAttestation(
                issuedAtUtc: NowUtc.AddHours(-2),
                expiresAtUtc: NowUtc.AddMinutes(-1)),
            "lifetime" => ValidAttestation(
                issuedAtUtc: NowUtc.AddDays(-1),
                expiresAtUtc: NowUtc.AddDays(8)),
            _ => throw new InvalidOperationException()
        };
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);

        AssertFailure(material.AttestationBytes, attestation, material, expected);
    }

    [Fact]
    public void Verify_BindsExternalAndDescriptorImageDigests()
    {
        var attestation = ValidAttestation();
        var material = TargetEnvironmentAttestationTrustTestFixture.Create(attestation, NowUtc);
        AssertFailure(
            material.AttestationBytes,
            attestation,
            material,
            CommandTargetEnvironmentAttestationTrustFailureCode.TargetImageMismatch,
            expectedTargetImageDigest: "sha256:" + new string('9', 64));

        var wrongDescriptor = ValidAttestation(
            descriptor: ValidDockerDescriptor("sha256:" + new string('8', 64)));
        var wrongDescriptorMaterial =
            TargetEnvironmentAttestationTrustTestFixture.Create(wrongDescriptor, NowUtc);
        AssertFailure(
            wrongDescriptorMaterial.AttestationBytes,
            wrongDescriptor,
            wrongDescriptorMaterial,
            CommandTargetEnvironmentAttestationTrustFailureCode.TargetImageMismatch);
    }

    private static string InsertAfterOpeningBrace(string json, string property)
    {
        var openingBrace = json.IndexOf('{', StringComparison.Ordinal);
        Assert.True(openingBrace >= 0);
        return json.Insert(openingBrace + 1, property);
    }

    private static void AssertFailure(
        byte[] attestationBytes,
        CommandTargetEnvironmentAttestation attestation,
        SignedTargetEnvironmentAttestationMaterial material,
        CommandTargetEnvironmentAttestationTrustFailureCode expected,
        string? expectedTargetImageDigest = null,
        long minimumAttestationSequence = 1,
        long minimumTrustBundleSequence = 1)
    {
        var exception = Assert.Throws<CommandTargetEnvironmentAttestationTrustException>(
            () => CommandTargetEnvironmentAttestationAdmission.Verify(
                attestationBytes,
                attestation,
                material.SignatureEnvelopeBytes,
                material.TrustBundleBytes,
                material.TrustBundleSha256,
                expectedTargetImageDigest ?? TargetImageDigest,
                minimumAttestationSequence,
                minimumTrustBundleSequence,
                NowUtc));

        Assert.Equal(expected, exception.FailureCode);
        Assert.DoesNotContain(material.KeyId, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TargetImageDigest, exception.Message, StringComparison.Ordinal);
    }

    private static CommandTargetEnvironmentAttestation ValidAttestation(
        long attestationSequence = 3,
        DateTimeOffset? issuedAtUtc = null,
        DateTimeOffset? expiresAtUtc = null,
        CommandTargetEnvironmentDescriptor? descriptor = null) => new(
        CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion,
        Guid.Parse("11111111-2222-3333-4444-555555555555"),
        attestationSequence,
        issuedAtUtc ?? NowUtc.AddMinutes(-5),
        expiresAtUtc ?? NowUtc.AddHours(1),
        TargetImageDigest,
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        new string('a', 64),
        new string('b', 64),
        descriptor ?? ValidDockerDescriptor(TargetImageDigest));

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
}
