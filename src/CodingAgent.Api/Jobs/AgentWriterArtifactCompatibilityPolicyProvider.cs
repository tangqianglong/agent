using System.Globalization;
using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;

namespace CodingAgent.Api.Jobs;

internal static class AgentWriterArtifactCompatibilityPolicyProvider
{
    public const string SectionName = "AgentWriterArtifactCompatibility";
    public const string PolicyPathKey = SectionName + ":PolicyPath";
    public const string PolicySha256Key = SectionName + ":PolicySha256";
    public const string SignaturePathKey = SectionName + ":SignaturePath";
    public const string TrustBundlePathKey = SectionName + ":TrustBundlePath";
    public const string TrustBundleSha256Key = SectionName + ":TrustBundleSha256";
    public const string MinimumPolicySequenceKey = SectionName + ":MinimumPolicySequence";
    public const string MinimumTrustBundleSequenceKey =
        SectionName + ":MinimumTrustBundleSequence";

    public static AgentWriterArtifactCompatibilityPolicy Load(
        IConfiguration configuration,
        AgentWriterArtifactIdentity currentTarget,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var configured = new[]
        {
            configuration[PolicyPathKey],
            configuration[PolicySha256Key],
            configuration[SignaturePathKey],
            configuration[TrustBundlePathKey],
            configuration[TrustBundleSha256Key],
            configuration[MinimumPolicySequenceKey],
            configuration[MinimumTrustBundleSequenceKey]
        };
        var configuredCount = configured.Count(value => !string.IsNullOrWhiteSpace(value));
        if (configuredCount == 0)
            return AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly;
        if (configuredCount != configured.Length)
        {
            throw new InvalidOperationException(
                "Writer artifact compatibility policy, detached signature, trust bundle, pinned digests, and sequence floors must be configured together.");
        }

        var policyPath = configured[0]!;
        var policySha256 = configured[1]!;
        var signaturePath = configured[2]!;
        var trustBundlePath = configured[3]!;
        var trustBundleSha256 = configured[4]!;
        if (!long.TryParse(
                configured[5],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var minimumPolicySequence) ||
            minimumPolicySequence <= 0 ||
            !long.TryParse(
                configured[6],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var minimumTrustBundleSequence) ||
            minimumTrustBundleSequence <= 0)
        {
            throw new InvalidOperationException(
                "Writer artifact compatibility sequence floors must be positive base-10 integers.");
        }
        if (!Path.IsPathFullyQualified(policyPath) ||
            !Path.IsPathFullyQualified(signaturePath) ||
            !Path.IsPathFullyQualified(trustBundlePath))
        {
            throw new InvalidOperationException(
                "Writer artifact compatibility policy, signature, and trust bundle paths must be absolute.");
        }

        var policyBytes = ReadStableFile(
            Path.GetFullPath(policyPath),
            AgentWriterArtifactCompatibilityPolicy.MaximumPolicyBytes,
            "policy");
        var signatureBytes = ReadStableFile(
            Path.GetFullPath(signaturePath),
            AgentWriterArtifactCompatibilitySignatureProtocol.MaximumSignatureEnvelopeBytes,
            "signature");
        var trustBundleBytes = ReadStableFile(
            Path.GetFullPath(trustBundlePath),
            AgentWriterArtifactCompatibilitySignatureProtocol.MaximumTrustBundleBytes,
            "trust bundle");

        try
        {
            return AgentWriterArtifactCompatibilityPolicyAdmission.VerifyAndLoad(
                policyBytes,
                policySha256,
                signatureBytes,
                trustBundleBytes,
                trustBundleSha256,
                minimumPolicySequence,
                minimumTrustBundleSequence,
                currentTarget,
                nowUtc);
        }
        catch (AgentWriterArtifactCompatibilityPolicyException exception)
        {
            throw new InvalidOperationException(
                $"Writer artifact compatibility policy was rejected: {exception.FailureCode}.");
        }
        catch (AgentWriterArtifactCompatibilityTrustException exception)
        {
            throw new InvalidOperationException(
                $"Writer artifact compatibility trust chain was rejected: {exception.FailureCode}.");
        }
    }

    private static byte[] ReadStableFile(string path, int maximumBytes, string artifactKind)
    {
        EnsureNoReparsePoints(path, artifactKind);
        var first = ReadOnce(path, maximumBytes, artifactKind);
        EnsureNoReparsePoints(path, artifactKind);
        var second = ReadOnce(path, maximumBytes, artifactKind);
        if (first.Length != second.Length ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(first),
                SHA256.HashData(second)))
        {
            throw new InvalidOperationException(
                $"Writer artifact compatibility {artifactKind} changed while it was read.");
        }
        return second;
    }

    private static byte[] ReadOnce(string path, int maximumBytes, string artifactKind)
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
            {
                throw new InvalidOperationException(
                    $"Writer artifact compatibility {artifactKind} size is outside the production limit.");
            }
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
            {
                throw new InvalidOperationException(
                    $"Writer artifact compatibility {artifactKind} changed while it was read.");
            }
            return bytes;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Writer artifact compatibility {artifactKind} could not be read.");
        }
    }

    private static void EnsureNoReparsePoints(string path, string artifactKind)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                $"Writer artifact compatibility {artifactKind} file does not exist.");
        }

        var current = new FileInfo(path);
        if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                $"Writer artifact compatibility {artifactKind} cannot be a reparse point.");
        }
        var directory = current.Directory;
        while (directory is not null)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException(
                    $"Writer artifact compatibility {artifactKind} path cannot traverse a reparse point.");
            }
            directory = directory.Parent;
        }
    }
}
