using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.ReplayContractPreflight;

public enum ReplayWriterArtifactAdmissionFailureCode
{
    TargetArtifactRootNotAbsolute,
    TargetArtifactRejected,
    PolicyConfigurationInvalid,
    PolicyPathNotAbsolute,
    PolicyFileNotFound,
    PolicyReparsePoint,
    PolicySizeInvalid,
    PolicyChangedDuringRead,
    PolicyReadFailed,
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
    PolicyRejected,
    TrustRejected
}

public sealed class ReplayWriterArtifactAdmissionException(
    ReplayWriterArtifactAdmissionFailureCode failureCode,
    AgentWriterArtifactCompatibilityPolicyFailureCode? policyFailureCode = null,
    AgentWriterArtifactCompatibilityTrustFailureCode? trustFailureCode = null)
    : Exception("Writer-artifact deployment admission inputs were rejected.")
{
    public ReplayWriterArtifactAdmissionFailureCode FailureCode { get; } = failureCode;
    public AgentWriterArtifactCompatibilityPolicyFailureCode? PolicyFailureCode { get; } =
        policyFailureCode;
    public AgentWriterArtifactCompatibilityTrustFailureCode? TrustFailureCode { get; } =
        trustFailureCode;
}

public sealed record ReplayWriterArtifactAdmissionContext(
    AgentWriterArtifactCompatibilityPolicy Policy,
    AgentWriterArtifactIdentity Target);

/// <summary>
/// Loads the exact target artifact identity and optional signed compatibility policy used by
/// deployment admission. Paths, digests, signatures, and public keys are never included in errors.
/// </summary>
public static class ReplayWriterArtifactAdmissionLoader
{
    public static ReplayWriterArtifactAdmissionContext Load(
        string targetArtifactRoot,
        string? policyPath,
        string? policySha256,
        string? signaturePath,
        string? trustBundlePath,
        string? trustBundleSha256,
        long? minimumPolicySequence,
        long? minimumTrustBundleSequence,
        DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(targetArtifactRoot) ||
            !Path.IsPathFullyQualified(targetArtifactRoot))
        {
            throw Failure(ReplayWriterArtifactAdmissionFailureCode.TargetArtifactRootNotAbsolute);
        }

        AgentWriterArtifactIdentity target;
        try
        {
            target = AgentWriterArtifactIdentityCalculator.Compute(targetArtifactRoot);
        }
        catch
        {
            throw Failure(ReplayWriterArtifactAdmissionFailureCode.TargetArtifactRejected);
        }

        var configured = new object?[]
        {
            policyPath,
            policySha256,
            signaturePath,
            trustBundlePath,
            trustBundleSha256,
            minimumPolicySequence,
            minimumTrustBundleSequence
        };
        var configuredCount = configured.Count(value => value switch
        {
            string text => !string.IsNullOrWhiteSpace(text),
            null => false,
            _ => true
        });
        if (configuredCount == 0)
        {
            return new ReplayWriterArtifactAdmissionContext(
                AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
                target);
        }
        if (configuredCount != configured.Length ||
            minimumPolicySequence is not long acceptedMinimumPolicySequence ||
            acceptedMinimumPolicySequence <= 0 ||
            minimumTrustBundleSequence is not long acceptedMinimumTrustBundleSequence ||
            acceptedMinimumTrustBundleSequence <= 0)
        {
            throw Failure(ReplayWriterArtifactAdmissionFailureCode.PolicyConfigurationInvalid);
        }
        if (!Path.IsPathFullyQualified(policyPath!))
            throw Failure(ReplayWriterArtifactAdmissionFailureCode.PolicyPathNotAbsolute);
        if (!Path.IsPathFullyQualified(signaturePath!))
            throw Failure(ReplayWriterArtifactAdmissionFailureCode.SignaturePathNotAbsolute);
        if (!Path.IsPathFullyQualified(trustBundlePath!))
            throw Failure(ReplayWriterArtifactAdmissionFailureCode.TrustBundlePathNotAbsolute);

        var policyBytes = ReadStableFile(
            Path.GetFullPath(policyPath!),
            AgentWriterArtifactCompatibilityPolicy.MaximumPolicyBytes,
            FileKind.Policy);
        var signatureBytes = ReadStableFile(
            Path.GetFullPath(signaturePath!),
            AgentWriterArtifactCompatibilitySignatureProtocol.MaximumSignatureEnvelopeBytes,
            FileKind.Signature);
        var trustBundleBytes = ReadStableFile(
            Path.GetFullPath(trustBundlePath!),
            AgentWriterArtifactCompatibilitySignatureProtocol.MaximumTrustBundleBytes,
            FileKind.TrustBundle);
        try
        {
            return new ReplayWriterArtifactAdmissionContext(
                AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(
                    policyBytes,
                    policySha256!,
                    signatureBytes,
                    trustBundleBytes,
                    trustBundleSha256!,
                    acceptedMinimumPolicySequence,
                    acceptedMinimumTrustBundleSequence,
                    target,
                    nowUtc),
                target);
        }
        catch (AgentWriterArtifactCompatibilityPolicyException exception)
        {
            throw new ReplayWriterArtifactAdmissionException(
                ReplayWriterArtifactAdmissionFailureCode.PolicyRejected,
                exception.FailureCode);
        }
        catch (AgentWriterArtifactCompatibilityTrustException exception)
        {
            throw new ReplayWriterArtifactAdmissionException(
                ReplayWriterArtifactAdmissionFailureCode.TrustRejected,
                trustFailureCode: exception.FailureCode);
        }
    }

    private static byte[] ReadStableFile(string path, int maximumBytes, FileKind kind)
    {
        EnsureNoReparsePoints(path, kind);
        var first = ReadOnce(path, maximumBytes, kind);
        EnsureNoReparsePoints(path, kind);
        var second = ReadOnce(path, maximumBytes, kind);
        if (first.Length != second.Length ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(first),
                SHA256.HashData(second)))
        {
            throw Failure(ChangedDuringRead(kind));
        }
        return second;
    }

    private static byte[] ReadOnce(string path, int maximumBytes, FileKind kind)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
            if (stream.Length is <= 0 || stream.Length > maximumBytes)
                throw Failure(SizeInvalid(kind));

            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
                throw Failure(ChangedDuringRead(kind));
            return bytes;
        }
        catch (ReplayWriterArtifactAdmissionException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Failure(ReadFailed(kind));
        }
    }

    private static void EnsureNoReparsePoints(string path, FileKind kind)
    {
        if (!File.Exists(path))
            throw Failure(FileNotFound(kind));

        var current = new FileInfo(path);
        if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
            throw Failure(ReparsePoint(kind));
        var directory = current.Directory;
        while (directory is not null)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw Failure(ReparsePoint(kind));
            directory = directory.Parent;
        }
    }

    private static ReplayWriterArtifactAdmissionFailureCode FileNotFound(FileKind kind) => kind switch
    {
        FileKind.Policy => ReplayWriterArtifactAdmissionFailureCode.PolicyFileNotFound,
        FileKind.Signature => ReplayWriterArtifactAdmissionFailureCode.SignatureFileNotFound,
        FileKind.TrustBundle => ReplayWriterArtifactAdmissionFailureCode.TrustBundleFileNotFound,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ReplayWriterArtifactAdmissionFailureCode ReparsePoint(FileKind kind) => kind switch
    {
        FileKind.Policy => ReplayWriterArtifactAdmissionFailureCode.PolicyReparsePoint,
        FileKind.Signature => ReplayWriterArtifactAdmissionFailureCode.SignatureReparsePoint,
        FileKind.TrustBundle => ReplayWriterArtifactAdmissionFailureCode.TrustBundleReparsePoint,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ReplayWriterArtifactAdmissionFailureCode SizeInvalid(FileKind kind) => kind switch
    {
        FileKind.Policy => ReplayWriterArtifactAdmissionFailureCode.PolicySizeInvalid,
        FileKind.Signature => ReplayWriterArtifactAdmissionFailureCode.SignatureSizeInvalid,
        FileKind.TrustBundle => ReplayWriterArtifactAdmissionFailureCode.TrustBundleSizeInvalid,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ReplayWriterArtifactAdmissionFailureCode ChangedDuringRead(FileKind kind) => kind switch
    {
        FileKind.Policy => ReplayWriterArtifactAdmissionFailureCode.PolicyChangedDuringRead,
        FileKind.Signature => ReplayWriterArtifactAdmissionFailureCode.SignatureChangedDuringRead,
        FileKind.TrustBundle => ReplayWriterArtifactAdmissionFailureCode.TrustBundleChangedDuringRead,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ReplayWriterArtifactAdmissionFailureCode ReadFailed(FileKind kind) => kind switch
    {
        FileKind.Policy => ReplayWriterArtifactAdmissionFailureCode.PolicyReadFailed,
        FileKind.Signature => ReplayWriterArtifactAdmissionFailureCode.SignatureReadFailed,
        FileKind.TrustBundle => ReplayWriterArtifactAdmissionFailureCode.TrustBundleReadFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ReplayWriterArtifactAdmissionException Failure(
        ReplayWriterArtifactAdmissionFailureCode code) => new(code);

    private enum FileKind
    {
        Policy,
        Signature,
        TrustBundle
    }
}
