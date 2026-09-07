using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;

namespace CodingAgent.ReplayContractPreflight;

public enum ReplayCommandTargetEnvironmentEvidenceFailureCode
{
    EvidencePathNotAbsolute,
    EvidenceFileNotFound,
    EvidenceReparsePoint,
    EvidenceSizeInvalid,
    EvidenceChangedDuringRead,
    EvidenceReadFailed,
    EvidenceDigestPinInvalid,
    EvidenceDigestMismatch,
    SignaturePathNotAbsolute,
    SignatureFileNotFound,
    SignatureReparsePoint,
    SignatureSizeInvalid,
    SignatureChangedDuringRead,
    SignatureReadFailed,
    TrustBundlePathNotAbsolute,
    TrustBundleFileNotFound,
    TrustBundleReparsePoint,
    TrustBundleSizeInvalid,
    TrustBundleChangedDuringRead,
    TrustBundleReadFailed,
    AttestationConfigurationInvalid,
    AttestationTrustRejected,
    InvalidUtf8Json,
    DuplicateJsonProperty,
    UnknownJsonProperty,
    InvalidEvidence,
    TargetImageMismatch,
    TargetWriterArtifactMismatch,
    ReplayManifestMismatch,
    TargetDescriptorRejected
}

public sealed class ReplayCommandTargetEnvironmentEvidenceException(
    ReplayCommandTargetEnvironmentEvidenceFailureCode failureCode,
    CommandTargetEnvironmentAttestationTrustFailureCode? trustFailureCode = null,
    Exception? innerException = null)
    : Exception("Command target-environment evidence was rejected.", innerException)
{
    public ReplayCommandTargetEnvironmentEvidenceFailureCode FailureCode { get; } = failureCode;
    public CommandTargetEnvironmentAttestationTrustFailureCode? TrustFailureCode { get; } =
        trustFailureCode;
}

public sealed record ReplayCommandTargetEnvironmentEvidenceContext(
    AgentDeploymentRouteIdentity DeploymentRoute,
    CommandTargetEnvironmentFingerprint Fingerprint);

/// <summary>
/// Loads an exact raw-byte digest-pinned and independently signed description of the production
/// command target. File-system admission remains local to the preflight tool, while document,
/// signature, artifact, manifest, and descriptor admission is shared with the runtime so the two
/// paths cannot silently acquire different trust semantics.
/// </summary>
public static class ReplayCommandTargetEnvironmentEvidenceLoader
{
    public const short CurrentSchemaVersion =
        CommandTargetEnvironmentAttestationSignatureProtocol.CurrentAttestationSchemaVersion;
    public const int MaximumEvidenceBytes =
        CommandTargetEnvironmentAttestationSignatureProtocol.MaximumAttestationBytes;

    public static ReplayCommandTargetEnvironmentEvidenceContext Load(
        string evidencePath,
        string evidenceSha256,
        string signaturePath,
        string trustBundlePath,
        string trustBundleSha256,
        string expectedTargetImageDigest,
        long minimumAttestationSequence,
        long minimumTrustBundleSequence,
        ReplayContractManifestEnvelope manifest,
        AgentWriterArtifactIdentity targetWriterArtifact,
        DateTimeOffset nowUtc) =>
        Load(
            evidencePath,
            evidenceSha256,
            signaturePath,
            trustBundlePath,
            trustBundleSha256,
            expectedTargetImageDigest,
            minimumAttestationSequence,
            minimumTrustBundleSequence,
            manifest,
            targetWriterArtifact,
            nowUtc,
            ReadOnce);

    internal static ReplayCommandTargetEnvironmentEvidenceContext Load(
        string evidencePath,
        string evidenceSha256,
        string signaturePath,
        string trustBundlePath,
        string trustBundleSha256,
        string expectedTargetImageDigest,
        long minimumAttestationSequence,
        long minimumTrustBundleSequence,
        ReplayContractManifestEnvelope manifest,
        AgentWriterArtifactIdentity targetWriterArtifact,
        DateTimeOffset nowUtc,
        Func<string, int, byte[]> readOnce)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(targetWriterArtifact);
        ArgumentNullException.ThrowIfNull(readOnce);

        ValidateConfiguration(
            evidencePath,
            evidenceSha256,
            signaturePath,
            trustBundlePath,
            trustBundleSha256,
            expectedTargetImageDigest,
            minimumAttestationSequence,
            minimumTrustBundleSequence,
            nowUtc);

        var evidenceBytes = ReadStableFile(
            Path.GetFullPath(evidencePath),
            MaximumEvidenceBytes,
            FileKind.Evidence,
            readOnce);
        var actualDigest = SHA256.HashData(evidenceBytes);
        var expectedDigest = Convert.FromHexString(evidenceSha256);
        if (!CryptographicOperations.FixedTimeEquals(actualDigest, expectedDigest))
            throw Failure(ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceDigestMismatch);

        var signatureBytes = ReadStableFile(
            Path.GetFullPath(signaturePath),
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumSignatureEnvelopeBytes,
            FileKind.Signature,
            readOnce);
        var trustBundleBytes = ReadStableFile(
            Path.GetFullPath(trustBundlePath),
            CommandTargetEnvironmentAttestationSignatureProtocol.MaximumTrustBundleBytes,
            FileKind.TrustBundle,
            readOnce);

        return ParseAndValidate(
            evidenceBytes,
            evidenceSha256,
            signatureBytes,
            trustBundleBytes,
            trustBundleSha256,
            expectedTargetImageDigest,
            minimumAttestationSequence,
            minimumTrustBundleSequence,
            manifest,
            targetWriterArtifact,
            nowUtc);
    }

    internal static ReplayCommandTargetEnvironmentEvidenceContext ParseAndValidate(
        ReadOnlySpan<byte> evidenceBytes,
        ReadOnlySpan<byte> signatureBytes,
        ReadOnlySpan<byte> trustBundleBytes,
        string trustBundleSha256,
        string expectedTargetImageDigest,
        long minimumAttestationSequence,
        long minimumTrustBundleSequence,
        ReplayContractManifestEnvelope manifest,
        AgentWriterArtifactIdentity targetWriterArtifact,
        DateTimeOffset nowUtc) =>
        ParseAndValidate(
            evidenceBytes,
            Convert.ToHexString(SHA256.HashData(evidenceBytes)).ToLowerInvariant(),
            signatureBytes,
            trustBundleBytes,
            trustBundleSha256,
            expectedTargetImageDigest,
            minimumAttestationSequence,
            minimumTrustBundleSequence,
            manifest,
            targetWriterArtifact,
            nowUtc);

    private static ReplayCommandTargetEnvironmentEvidenceContext ParseAndValidate(
        ReadOnlySpan<byte> evidenceBytes,
        string evidenceSha256,
        ReadOnlySpan<byte> signatureBytes,
        ReadOnlySpan<byte> trustBundleBytes,
        string trustBundleSha256,
        string expectedTargetImageDigest,
        long minimumAttestationSequence,
        long minimumTrustBundleSequence,
        ReplayContractManifestEnvelope manifest,
        AgentWriterArtifactIdentity targetWriterArtifact,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(targetWriterArtifact);

        try
        {
            var admitted = CommandTargetEnvironmentDocumentAdmission.Admit(
                evidenceBytes,
                evidenceSha256,
                signatureBytes,
                trustBundleBytes,
                trustBundleSha256,
                expectedTargetImageDigest,
                minimumAttestationSequence,
                minimumTrustBundleSequence,
                manifest.Sha256,
                targetWriterArtifact,
                nowUtc);
            return new ReplayCommandTargetEnvironmentEvidenceContext(
                admitted.DeploymentRoute,
                admitted.Fingerprint);
        }
        catch (CommandTargetEnvironmentDocumentException exception)
        {
            throw Failure(
                MapFailure(exception),
                exception.TrustFailureCode,
                exception);
        }
    }

    private static ReplayCommandTargetEnvironmentEvidenceFailureCode MapFailure(
        CommandTargetEnvironmentDocumentException exception) =>
        exception.FailureCode switch
        {
            CommandTargetEnvironmentDocumentFailureCode.EvidenceRequired or
            CommandTargetEnvironmentDocumentFailureCode.EvidenceTooLarge =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceSizeInvalid,
            CommandTargetEnvironmentDocumentFailureCode.EvidenceDigestPinInvalid =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceDigestPinInvalid,
            CommandTargetEnvironmentDocumentFailureCode.EvidenceDigestMismatch =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceDigestMismatch,
            CommandTargetEnvironmentDocumentFailureCode.InvalidUtf8Json =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.InvalidUtf8Json,
            CommandTargetEnvironmentDocumentFailureCode.DuplicateJsonProperty =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.DuplicateJsonProperty,
            CommandTargetEnvironmentDocumentFailureCode.UnknownJsonProperty =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.UnknownJsonProperty,
            CommandTargetEnvironmentDocumentFailureCode.InvalidEvidence =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.InvalidEvidence,
            CommandTargetEnvironmentDocumentFailureCode.AttestationTrustRejected
                when exception.TrustFailureCode ==
                    CommandTargetEnvironmentAttestationTrustFailureCode.TargetImageMismatch =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetImageMismatch,
            CommandTargetEnvironmentDocumentFailureCode.AttestationTrustRejected =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.AttestationTrustRejected,
            CommandTargetEnvironmentDocumentFailureCode.TargetWriterArtifactMismatch =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetWriterArtifactMismatch,
            CommandTargetEnvironmentDocumentFailureCode.ReplayManifestMismatch =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.ReplayManifestMismatch,
            CommandTargetEnvironmentDocumentFailureCode.TargetDescriptorRejected =>
                ReplayCommandTargetEnvironmentEvidenceFailureCode.TargetDescriptorRejected,
            _ => throw new ArgumentOutOfRangeException(nameof(exception))
        };

    private static void ValidateConfiguration(
        string evidencePath,
        string evidenceSha256,
        string signaturePath,
        string trustBundlePath,
        string trustBundleSha256,
        string expectedTargetImageDigest,
        long minimumAttestationSequence,
        long minimumTrustBundleSequence,
        DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(evidencePath) || !Path.IsPathFullyQualified(evidencePath))
            throw Failure(ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidencePathNotAbsolute);
        if (!CommandCaptureContract.IsLowerSha256(evidenceSha256))
            throw Failure(ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceDigestPinInvalid);
        if (string.IsNullOrWhiteSpace(signaturePath) || !Path.IsPathFullyQualified(signaturePath))
            throw Failure(ReplayCommandTargetEnvironmentEvidenceFailureCode.SignaturePathNotAbsolute);
        if (string.IsNullOrWhiteSpace(trustBundlePath) || !Path.IsPathFullyQualified(trustBundlePath))
            throw Failure(ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundlePathNotAbsolute);
        if (!CommandCaptureContract.IsLowerSha256(trustBundleSha256))
        {
            throw Failure(
                ReplayCommandTargetEnvironmentEvidenceFailureCode.AttestationTrustRejected,
                CommandTargetEnvironmentAttestationTrustFailureCode.InvalidPinnedTrustBundleDigest);
        }
        if (!CommandTargetEnvironmentAttestationSignatureProtocol.IsCanonicalTargetImageDigest(
                expectedTargetImageDigest) ||
            minimumAttestationSequence <= 0 ||
            minimumTrustBundleSequence <= 0 ||
            nowUtc.Offset != TimeSpan.Zero)
        {
            throw Failure(
                ReplayCommandTargetEnvironmentEvidenceFailureCode.AttestationConfigurationInvalid);
        }
    }

    private static byte[] ReadStableFile(
        string path,
        int maximumBytes,
        FileKind kind,
        Func<string, int, byte[]> readOnce)
    {
        EnsureNoReparsePoints(path, kind);
        var first = InvokeRead(path, maximumBytes, kind, readOnce);
        if (first.Length is <= 0 || first.Length > maximumBytes)
            throw Failure(SizeInvalid(kind));
        EnsureNoReparsePoints(path, kind);
        var second = InvokeRead(path, maximumBytes, kind, readOnce);
        if (second.Length is <= 0 || second.Length > maximumBytes)
            throw Failure(SizeInvalid(kind));
        if (first.Length != second.Length ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(first),
                SHA256.HashData(second)))
        {
            throw Failure(ChangedDuringRead(kind));
        }
        return second;
    }

    private static byte[] InvokeRead(
        string path,
        int maximumBytes,
        FileKind kind,
        Func<string, int, byte[]> readOnce)
    {
        try
        {
            return readOnce(path, maximumBytes);
        }
        catch (StableReadDriftException exception)
        {
            throw Failure(ChangedDuringRead(kind), innerException: exception);
        }
        catch (ReplayCommandTargetEnvironmentEvidenceException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException)
        {
            throw Failure(ReadFailed(kind), innerException: exception);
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
            throw new StableReadDriftException();
        return bytes;
    }

    private static void EnsureNoReparsePoints(string path, FileKind kind)
    {
        if (!File.Exists(path))
            throw Failure(FileNotFound(kind));

        var file = new FileInfo(path);
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw Failure(ReparsePoint(kind));
        var directory = file.Directory;
        while (directory is not null)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw Failure(ReparsePoint(kind));
            directory = directory.Parent;
        }
    }

    private static ReplayCommandTargetEnvironmentEvidenceFailureCode FileNotFound(FileKind kind) =>
        kind switch
        {
            FileKind.Evidence => ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceFileNotFound,
            FileKind.Signature => ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureFileNotFound,
            FileKind.TrustBundle => ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleFileNotFound,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static ReplayCommandTargetEnvironmentEvidenceFailureCode ReparsePoint(FileKind kind) =>
        kind switch
        {
            FileKind.Evidence => ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceReparsePoint,
            FileKind.Signature => ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureReparsePoint,
            FileKind.TrustBundle => ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleReparsePoint,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static ReplayCommandTargetEnvironmentEvidenceFailureCode SizeInvalid(FileKind kind) =>
        kind switch
        {
            FileKind.Evidence => ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceSizeInvalid,
            FileKind.Signature => ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureSizeInvalid,
            FileKind.TrustBundle => ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleSizeInvalid,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static ReplayCommandTargetEnvironmentEvidenceFailureCode ChangedDuringRead(FileKind kind) =>
        kind switch
        {
            FileKind.Evidence => ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceChangedDuringRead,
            FileKind.Signature => ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureChangedDuringRead,
            FileKind.TrustBundle => ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleChangedDuringRead,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static ReplayCommandTargetEnvironmentEvidenceFailureCode ReadFailed(FileKind kind) =>
        kind switch
        {
            FileKind.Evidence => ReplayCommandTargetEnvironmentEvidenceFailureCode.EvidenceReadFailed,
            FileKind.Signature => ReplayCommandTargetEnvironmentEvidenceFailureCode.SignatureReadFailed,
            FileKind.TrustBundle => ReplayCommandTargetEnvironmentEvidenceFailureCode.TrustBundleReadFailed,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static ReplayCommandTargetEnvironmentEvidenceException Failure(
        ReplayCommandTargetEnvironmentEvidenceFailureCode code,
        CommandTargetEnvironmentAttestationTrustFailureCode? trustFailureCode = null,
        Exception? innerException = null) => new(code, trustFailureCode, innerException);

    private sealed class StableReadDriftException : IOException;

    private enum FileKind
    {
        Evidence,
        Signature,
        TrustBundle
    }
}
