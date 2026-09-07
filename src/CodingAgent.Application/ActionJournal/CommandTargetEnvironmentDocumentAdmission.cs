using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Execution;

namespace CodingAgent.Application.ActionJournal;

public enum CommandTargetEnvironmentDocumentFailureCode
{
    EvidenceRequired,
    EvidenceTooLarge,
    EvidenceDigestPinInvalid,
    EvidenceDigestMismatch,
    InvalidUtf8Json,
    DuplicateJsonProperty,
    UnknownJsonProperty,
    InvalidEvidence,
    AttestationTrustRejected,
    TargetWriterArtifactMismatch,
    ReplayManifestMismatch,
    TargetDescriptorRejected
}

public sealed class CommandTargetEnvironmentDocumentException(
    CommandTargetEnvironmentDocumentFailureCode failureCode,
    CommandTargetEnvironmentAttestationTrustFailureCode? trustFailureCode = null,
    Exception? innerException = null)
    : Exception("Command target-environment evidence document was rejected.", innerException)
{
    public CommandTargetEnvironmentDocumentFailureCode FailureCode { get; } = failureCode;
    public CommandTargetEnvironmentAttestationTrustFailureCode? TrustFailureCode { get; } =
        trustFailureCode;
}

public sealed record AdmittedCommandTargetEnvironment(
    AgentDeploymentRouteIdentity DeploymentRoute,
    CommandTargetEnvironmentAttestation Attestation,
    CommandTargetEnvironmentFingerprint Fingerprint);

/// <summary>
/// Authenticates and admits exact target-environment attestation bytes. The deployment route is the
/// digest of those exact bytes, after the detached signature, trust bundle, writer artifact, replay
/// manifest, image subject, validity and sequence floors have all passed validation.
/// </summary>
public static class CommandTargetEnvironmentDocumentAdmission
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 32
    };
    private static readonly HashSet<string> RootProperties = Exact(
        "schemaVersion",
        "attestationId",
        "attestationSequence",
        "issuedAtUtc",
        "expiresAtUtc",
        "targetImageDigest",
        "targetWriterArtifactSchemaVersion",
        "targetWriterArtifactSha256",
        "replayManifestSha256",
        "descriptor");

    private static readonly HashSet<string> DescriptorProperties = Exact(
        "schema",
        "configuredBackend",
        "routingContractId",
        "defaultCommandTimeoutSeconds",
        "maxOutputCharactersPerStream",
        "host",
        "docker");

    private static readonly HashSet<string> HostProperties = Exact(
        "environmentDescriptorContractId",
        "backendContractId",
        "lifecycleContractId",
        "captureContractId",
        "runtime",
        "environment",
        "executables");

    private static readonly HashSet<string> HostRuntimeProperties = Exact(
        "osDescription",
        "osArchitecture",
        "processArchitecture",
        "frameworkDescription",
        "runtimeIdentifier",
        "runtimeVersion",
        "is64BitProcess");

    private static readonly HashSet<string> EnvironmentEntryProperties = Exact(
        "name",
        "isDefined",
        "valueSha256");

    private static readonly HashSet<string> HostExecutableProperties = Exact(
        "name",
        "pathSha256",
        "contentSha256",
        "length");

    private static readonly HashSet<string> DockerProperties = Exact(
        "environmentDescriptorContractId",
        "backendContractId",
        "lifecycleContractId",
        "captureContractId",
        "dockerClientProfile",
        "dockerExecutableName",
        "dockerExecutablePathSha256",
        "dockerExecutableContentSha256",
        "dockerExecutableLength",
        "dockerHostSha256",
        "dockerTlsCaCertificatePathSha256",
        "dockerTlsClientCertificatePathSha256",
        "dockerTlsClientKeyPathSha256",
        "dockerTlsCaCertificateBundleSha256",
        "dockerTlsCaCertificateCount",
        "dockerTlsClientCertificateBundleSha256",
        "dockerTlsClientCertificateCount",
        "dockerTlsClientLeafCertificateSha256",
        "dockerTlsClientPublicKeySpkiSha256",
        "dockerExpectedServerLeafCertificateSha256",
        "dockerExpectedServerPublicKeySpkiSha256",
        "dockerCliConfigDirectorySha256",
        "dockerTlsVerify",
        "clearInheritedEnvironment",
        "dockerImage",
        "dockerInstanceId",
        "dockerExpectedDaemonIdSha256",
        "containerWorkspacePath",
        "containerCachePath",
        "containerUser",
        "networkMode",
        "restoreNetworkMode",
        "pullPolicy",
        "dockerLogDriver",
        "dockerLogMaxSizeMegabytes",
        "dockerLogMaxFiles",
        "cpuLimit",
        "memoryLimitBytes",
        "pidsLimit",
        "tempFileSystemBytes",
        "readOnlyRootFileSystem",
        "commandCaptureSchema",
        "commandCaptureArtifactDirectory");

    public static AdmittedCommandTargetEnvironment Admit(
        ReadOnlySpan<byte> exactEvidenceBytes,
        string expectedEvidenceSha256,
        ReadOnlySpan<byte> signatureEnvelopeBytes,
        ReadOnlySpan<byte> trustBundleBytes,
        string expectedTrustBundleSha256,
        string expectedTargetImageDigest,
        long minimumAttestationSequence,
        long minimumTrustBundleSequence,
        string expectedReplayManifestSha256,
        AgentWriterArtifactIdentity expectedTargetWriterArtifact,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(expectedTargetWriterArtifact);
        if (exactEvidenceBytes.IsEmpty)
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.EvidenceRequired);
        if (exactEvidenceBytes.Length >
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumAttestationBytes)
        {
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.EvidenceTooLarge);
        }
        if (!CommandCaptureContract.IsLowerSha256(expectedEvidenceSha256))
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.EvidenceDigestPinInvalid);
        if (!CommandCaptureContract.IsLowerSha256(expectedReplayManifestSha256) ||
            !AgentWriterArtifactIdentityProtocol.IsValid(expectedTargetWriterArtifact))
        {
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence);
        }

        var actualEvidenceDigest = SHA256.HashData(exactEvidenceBytes);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expectedEvidenceSha256),
                actualEvidenceDigest))
        {
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.EvidenceDigestMismatch);
        }

        CommandTargetEnvironmentAttestation attestation;
        using (var document = Parse(exactEvidenceBytes))
        {
            EnsureNoDuplicateProperties(document.RootElement);
            EnsureKnownProperties(document.RootElement);
            try
            {
                attestation = JsonSerializer.Deserialize<CommandTargetEnvironmentAttestation>(
                                  exactEvidenceBytes,
                                  SerializerOptions)
                              ?? throw Failure(
                                  CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence);
            }
            catch (CommandTargetEnvironmentDocumentException)
            {
                throw;
            }
            catch (JsonException exception) when (IsUnknownProperty(exception))
            {
                throw Failure(
                    CommandTargetEnvironmentDocumentFailureCode.UnknownJsonProperty,
                    innerException: exception);
            }
            catch (JsonException exception)
            {
                throw Failure(
                    CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence,
                    innerException: exception);
            }

            if (!HasCanonicalRootScalars(document.RootElement, attestation))
                throw Failure(CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence);
        }

        try
        {
            CommandTargetEnvironmentAttestationAdmission.Verify(
                exactEvidenceBytes,
                attestation,
                signatureEnvelopeBytes,
                trustBundleBytes,
                expectedTrustBundleSha256,
                expectedTargetImageDigest,
                minimumAttestationSequence,
                minimumTrustBundleSequence,
                nowUtc);
        }
        catch (CommandTargetEnvironmentAttestationTrustException exception)
        {
            throw Failure(
                CommandTargetEnvironmentDocumentFailureCode.AttestationTrustRejected,
                exception.FailureCode,
                exception);
        }

        if (attestation.TargetWriterArtifactSchemaVersion !=
            expectedTargetWriterArtifact.SchemaVersion ||
            !FixedTimeDigestEquals(
                attestation.TargetWriterArtifactSha256,
                expectedTargetWriterArtifact.Sha256))
        {
            throw Failure(
                CommandTargetEnvironmentDocumentFailureCode.TargetWriterArtifactMismatch);
        }
        if (!FixedTimeDigestEquals(
                attestation.ReplayManifestSha256,
                expectedReplayManifestSha256))
        {
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.ReplayManifestMismatch);
        }

        CommandTargetEnvironmentFingerprint fingerprint;
        try
        {
            fingerprint = CommandTargetEnvironmentContractProtocol.Create(attestation.Descriptor);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or
            DurableOperationIntegrityException)
        {
            throw Failure(
                CommandTargetEnvironmentDocumentFailureCode.TargetDescriptorRejected,
                innerException: exception);
        }

        return new AdmittedCommandTargetEnvironment(
            new AgentDeploymentRouteIdentity(
                AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                expectedEvidenceSha256),
            attestation,
            fingerprint);
    }

    private static JsonDocument Parse(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonDocument.Parse(
                bytes.ToArray(),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = SerializerOptions.MaxDepth
                });
        }
        catch (JsonException exception)
        {
            throw Failure(
                CommandTargetEnvironmentDocumentFailureCode.InvalidUtf8Json,
                innerException: exception);
        }
    }

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        throw Failure(
                            CommandTargetEnvironmentDocumentFailureCode.DuplicateJsonProperty);
                    }
                    EnsureNoDuplicateProperties(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    EnsureNoDuplicateProperties(item);
                break;
        }
    }


    private static void EnsureKnownProperties(JsonElement root)
    {
        EnsureExactObject(root, RootProperties);
        var descriptor = Required(root, "descriptor", JsonValueKind.Object);
        EnsureExactObject(descriptor, DescriptorProperties);

        var host = Required(descriptor, "host");
        var docker = Required(descriptor, "docker");
        if (host.ValueKind == JsonValueKind.Object)
        {
            EnsureExactObject(host, HostProperties);
            var runtime = Required(host, "runtime", JsonValueKind.Object);
            EnsureExactObject(runtime, HostRuntimeProperties);
            var environment = Required(host, "environment", JsonValueKind.Array);
            foreach (var entry in environment.EnumerateArray())
                EnsureExactObject(entry, EnvironmentEntryProperties);
            var executables = Required(host, "executables", JsonValueKind.Array);
            foreach (var executable in executables.EnumerateArray())
                EnsureExactObject(executable, HostExecutableProperties);
        }
        else if (host.ValueKind != JsonValueKind.Null)
        {
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence);
        }

        if (docker.ValueKind == JsonValueKind.Object)
            EnsureExactObject(docker, DockerProperties);
        else if (docker.ValueKind != JsonValueKind.Null)
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence);
    }

    private static JsonElement Required(
        JsonElement value,
        string propertyName,
        JsonValueKind? expectedKind = null)
    {
        if (!value.TryGetProperty(propertyName, out var property) ||
            expectedKind is not null && property.ValueKind != expectedKind)
        {
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence);
        }
        return property;
    }

    private static void EnsureExactObject(JsonElement value, HashSet<string> expectedProperties)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence);

        var count = 0;
        foreach (var property in value.EnumerateObject())
        {
            count++;
            if (!expectedProperties.Contains(property.Name))
                throw Failure(CommandTargetEnvironmentDocumentFailureCode.UnknownJsonProperty);
        }
        if (count != expectedProperties.Count)
            throw Failure(CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence);
    }

    private static HashSet<string> Exact(params string[] values) =>
        new(values, StringComparer.Ordinal);
    private static bool HasCanonicalRootScalars(
        JsonElement root,
        CommandTargetEnvironmentAttestation attestation)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetString(root, "attestationId", out var attestationId) ||
            !TryGetString(root, "issuedAtUtc", out var issuedAtUtc) ||
            !TryGetString(root, "expiresAtUtc", out var expiresAtUtc))
        {
            return false;
        }

        return string.Equals(
                   attestationId,
                   attestation.AttestationId.ToString("D"),
                   StringComparison.Ordinal) &&
               string.Equals(
                   issuedAtUtc,
                   SerializeCanonicalDateTimeOffset(attestation.IssuedAtUtc),
                   StringComparison.Ordinal) &&
               string.Equals(
                   expiresAtUtc,
                   SerializeCanonicalDateTimeOffset(attestation.ExpiresAtUtc),
                   StringComparison.Ordinal);
    }

    private static bool TryGetString(
        JsonElement root,
        string propertyName,
        out string? value)
    {
        value = null;
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        value = property.GetString();
        return value is not null;
    }

    private static string SerializeCanonicalDateTimeOffset(DateTimeOffset value)
    {
        var json = JsonSerializer.Serialize(value, SerializerOptions);
        return json[1..^1];
    }

    private static bool FixedTimeDigestEquals(string? left, string? right)
    {
        if (left is null || right is null ||
            !CommandCaptureContract.IsLowerSha256(left) ||
            !CommandCaptureContract.IsLowerSha256(right))
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));
    }

    private static bool IsUnknownProperty(JsonException exception) =>
        exception.Message.Contains("could not be mapped", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("unmapped", StringComparison.OrdinalIgnoreCase);

    private static CommandTargetEnvironmentDocumentException Failure(
        CommandTargetEnvironmentDocumentFailureCode failureCode,
        CommandTargetEnvironmentAttestationTrustFailureCode? trustFailureCode = null,
        Exception? innerException = null) =>
        new(failureCode, trustFailureCode, innerException);
}
