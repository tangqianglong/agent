using System.Security.Cryptography;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.Api.Jobs;

public sealed record AgentDeploymentRouteAdmissionContext(
    AgentDeploymentRouteIdentity DeploymentRoute,
    CommandTargetEnvironmentFingerprint? TargetEnvironment,
    bool SignedAttestationAdmitted);

/// <summary>
/// Admits one immutable deployment route before an API can enqueue SQL jobs or a Worker can claim
/// them. The route is the digest of exact signed target-attestation bytes, not a tag, Pod name,
/// Deployment name, protocol version, or mutable environment variable.
/// </summary>
internal static class AgentDeploymentRouteAdmissionProvider
{
    private const int MaximumReplayManifestBytes = 1024 * 1024;

    public static AgentDeploymentRouteAdmissionContext Load(
        AgentDeploymentRouteOptions options,
        bool requireSignedAttestation,
        bool validateWorkerTarget,
        AgentWriterArtifactIdentity currentWriterArtifact,
        AgentExecutionOptions executionOptions,
        AgentOptions agentOptions,
        DateTimeOffset nowUtc) =>
        Load(
            options,
            requireSignedAttestation,
            validateWorkerTarget,
            currentWriterArtifact,
            new CommandExecutionEnvironmentFingerprintProvider(executionOptions, agentOptions),
            nowUtc,
            ReadOnce);

    public static AgentDeploymentRouteAdmissionContext Load(
        AgentDeploymentRouteOptions options,
        bool requireSignedAttestation,
        bool validateWorkerTarget,
        AgentWriterArtifactIdentity currentWriterArtifact,
        ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider,
        DateTimeOffset nowUtc) =>
        Load(
            options,
            requireSignedAttestation,
            validateWorkerTarget,
            currentWriterArtifact,
            environmentFingerprintProvider,
            nowUtc,
            ReadOnce);

    internal static AgentDeploymentRouteAdmissionContext Load(
        AgentDeploymentRouteOptions options,
        bool requireSignedAttestation,
        bool validateWorkerTarget,
        AgentWriterArtifactIdentity currentWriterArtifact,
        AgentExecutionOptions executionOptions,
        AgentOptions agentOptions,
        DateTimeOffset nowUtc,
        Func<string, int, byte[]> readOnce)
    {
        ArgumentNullException.ThrowIfNull(executionOptions);
        ArgumentNullException.ThrowIfNull(agentOptions);
        return Load(
            options,
            requireSignedAttestation,
            validateWorkerTarget,
            currentWriterArtifact,
            new CommandExecutionEnvironmentFingerprintProvider(executionOptions, agentOptions),
            nowUtc,
            readOnce);
    }

    private static AgentDeploymentRouteAdmissionContext Load(
        AgentDeploymentRouteOptions options,
        bool requireSignedAttestation,
        bool validateWorkerTarget,
        AgentWriterArtifactIdentity currentWriterArtifact,
        ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider,
        DateTimeOffset nowUtc,
        Func<string, int, byte[]> readOnce)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(currentWriterArtifact);
        ArgumentNullException.ThrowIfNull(environmentFingerprintProvider);
        ArgumentNullException.ThrowIfNull(readOnce);

        if (nowUtc.Offset != TimeSpan.Zero)
            throw InvalidConfiguration("the admission clock must be UTC");

        if (!options.HasAnySignedAttestationSetting())
        {
            if (requireSignedAttestation)
            {
                throw InvalidConfiguration(
                    "a complete signed target-environment attestation is required for SQL or Production routing");
            }
            if (!string.IsNullOrEmpty(options.DevelopmentRouteSha256) &&
                CommandCaptureContract.IsLowerSha256(options.DevelopmentRouteSha256))
            {
                return new AgentDeploymentRouteAdmissionContext(
                    new AgentDeploymentRouteIdentity(
                        AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                        options.DevelopmentRouteSha256),
                    TargetEnvironment: null,
                    SignedAttestationAdmitted: false);
            }
            throw InvalidConfiguration(
                "the File/Combined development topology requires an explicit canonical DevelopmentRouteSha256");
        }

        if (!options.HasCompleteSignedAttestationSettings())
        {
            throw InvalidConfiguration(
                "evidence, detached signature, trust bundle, replay manifest, pinned digests, image digest, and positive sequence floors must be configured together");
        }
        if (!string.IsNullOrWhiteSpace(options.DevelopmentRouteSha256))
        {
            throw InvalidConfiguration(
                "DevelopmentRouteSha256 cannot be configured together with a signed deployment route");
        }
        if (!Path.IsPathFullyQualified(options.EvidencePath) ||
            !Path.IsPathFullyQualified(options.SignaturePath) ||
            !Path.IsPathFullyQualified(options.TrustBundlePath) ||
            !Path.IsPathFullyQualified(options.ReplayManifestPath))
        {
            throw InvalidConfiguration(
                "evidence, signature, trust-bundle, and replay-manifest paths must be absolute");
        }

        var evidenceBytes = ReadStableFile(
            Path.GetFullPath(options.EvidencePath),
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumAttestationBytes,
            "evidence",
            readOnce);
        var signatureBytes = ReadStableFile(
            Path.GetFullPath(options.SignaturePath),
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumSignatureEnvelopeBytes,
            "signature",
            readOnce);
        var trustBundleBytes = ReadStableFile(
            Path.GetFullPath(options.TrustBundlePath),
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumTrustBundleBytes,
            "trust bundle",
            readOnce);
        var replayManifestBytes = ReadStableFile(
            Path.GetFullPath(options.ReplayManifestPath),
            MaximumReplayManifestBytes,
            "replay manifest",
            readOnce);
        if (!FixedTimeDigestEquals(Hash(replayManifestBytes), options.ReplayManifestSha256))
        {
            throw new InvalidOperationException(
                "Agent deployment route replay manifest did not match its configured digest pin.");
        }

        AdmittedCommandTargetEnvironment admitted;
        try
        {
            admitted = CommandTargetEnvironmentDocumentAdmission.Admit(
                evidenceBytes,
                options.EvidenceSha256,
                signatureBytes,
                trustBundleBytes,
                options.TrustBundleSha256,
                options.TargetImageDigest,
                options.MinimumAttestationSequence,
                options.MinimumTrustBundleSequence,
                options.ReplayManifestSha256,
                currentWriterArtifact,
                nowUtc);
        }
        catch (CommandTargetEnvironmentDocumentException exception)
        {
            var trustSuffix = exception.TrustFailureCode is null
                ? string.Empty
                : $"/{exception.TrustFailureCode}";
            throw new InvalidOperationException(
                $"Agent deployment route attestation was rejected: {exception.FailureCode}{trustSuffix}.",
                exception);
        }

        if (validateWorkerTarget)
        {
            CommandTargetEnvironmentFingerprint localTarget;
            try
            {
                localTarget = environmentFingerprintProvider.ComputeTarget();
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidOperationException or
                DurableOperationIntegrityException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    "Worker could not compute its local command target for deployment-route admission.",
                    exception);
            }

            if (!TargetEquals(admitted.Fingerprint, localTarget))
            {
                throw new InvalidOperationException(
                    "Worker local command target does not exactly match the signed deployment-route attestation.");
            }
        }

        return new AgentDeploymentRouteAdmissionContext(
            admitted.DeploymentRoute,
            admitted.Fingerprint,
            SignedAttestationAdmitted: true);
    }

    private static bool TargetEquals(
        CommandTargetEnvironmentFingerprint expected,
        CommandTargetEnvironmentFingerprint actual) =>
        expected.SchemaVersion == actual.SchemaVersion &&
        string.Equals(expected.DescriptorContractId, actual.DescriptorContractId, StringComparison.Ordinal) &&
        FixedTimeDigestEquals(expected.Sha256, actual.Sha256);

    private static string Hash(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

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

    private static byte[] ReadStableFile(
        string path,
        int maximumBytes,
        string artifactKind,
        Func<string, int, byte[]> readOnce)
    {
        EnsureNoReparsePoints(path, artifactKind);
        var first = InvokeRead(path, maximumBytes, artifactKind, readOnce);
        EnsureNoReparsePoints(path, artifactKind);
        var second = InvokeRead(path, maximumBytes, artifactKind, readOnce);
        if (first.Length != second.Length ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(first),
                SHA256.HashData(second)))
        {
            throw new InvalidOperationException(
                $"Agent deployment route {artifactKind} changed while it was read.");
        }
        return second;
    }

    private static byte[] InvokeRead(
        string path,
        int maximumBytes,
        string artifactKind,
        Func<string, int, byte[]> readOnce)
    {
        try
        {
            var bytes = readOnce(path, maximumBytes);
            if (bytes.Length is <= 0 || bytes.Length > maximumBytes)
            {
                throw new InvalidOperationException(
                    $"Agent deployment route {artifactKind} size is outside the production limit.");
            }
            return bytes;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException)
        {
            throw new InvalidOperationException(
                $"Agent deployment route {artifactKind} could not be read.",
                exception);
        }
    }

    private static byte[] ReadOnce(string path, int maximumBytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);
        if (stream.Length is <= 0 || stream.Length > maximumBytes)
            return [];

        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
        {
            throw new InvalidOperationException(
                "Agent deployment route file changed while it was read.");
        }
        return bytes;
    }

    private static void EnsureNoReparsePoints(string path, string artifactKind)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                $"Agent deployment route {artifactKind} file does not exist.");
        }

        var current = new FileInfo(path);
        if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                $"Agent deployment route {artifactKind} cannot be a reparse point.");
        }
        var directory = current.Directory;
        while (directory is not null)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException(
                    $"Agent deployment route {artifactKind} path cannot traverse a reparse point.");
            }
            directory = directory.Parent;
        }
    }

    private static InvalidOperationException InvalidConfiguration(string detail) =>
        new($"AgentDeploymentRoute configuration is invalid: {detail}.");
}
