using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Application.Utilities;

/// <summary>
/// Canonical, low-sensitivity hashes used to bind durable approval journal records to observable
/// Git objects. The evidence deliberately excludes source contents and physical workspace paths.
/// </summary>
public static class ApprovalGitEvidence
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public const int CandidateVersion = 1;
    public const int DecisionVersion = 2;
    public const int IntegrationVersion = 1;

    private const string AffectedPathsDomain = "approval-candidate-paths/v1";
    private const string IntegrationIdentityDomain = "approval-cherry-pick/v2";

    public static string HashMessage(string message) =>
        Sha256Hex(StrictUtf8.GetBytes(NormalizeMessage(message)));

    public static string NormalizeMessage(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateWellFormedUtf16(message, nameof(message));
        return message.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd('\n');
    }

    public static string BuildCherryPickMessage(string sourceMessage, string sourceCommitSha)
    {
        if (!IsFullObjectId(sourceCommitSha))
            throw new ArgumentException("Source commit SHA must be a full Git object ID.", nameof(sourceCommitSha));
        return $"{NormalizeMessage(sourceMessage)}\n\n(cherry picked from commit {sourceCommitSha.ToLowerInvariant()})";
    }

    public static string HashPaths(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var canonical = paths.Select(NormalizePath)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        if (canonical.Length == 0)
            throw new ArgumentException("Approval evidence requires at least one affected path.", nameof(paths));
        if (canonical.Distinct(StringComparer.Ordinal).Count() != canonical.Length)
            throw new ArgumentException("Approval evidence contains duplicate affected paths.", nameof(paths));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, AffectedPathsDomain);
        Append(hash, canonical.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var path in canonical) Append(hash, path);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static string ComputeIntegrationIdentity(
        Guid decisionOperationId,
        string baseHeadSha,
        string sourceCommitSha,
        string integrationHeadSha,
        string treeSha,
        string messageHash)
    {
        if (decisionOperationId == Guid.Empty)
            throw new ArgumentException("Decision operation ID cannot be empty.", nameof(decisionOperationId));
        foreach (var objectId in new[] { baseHeadSha, sourceCommitSha, integrationHeadSha, treeSha })
        {
            if (!IsFullObjectId(objectId))
                throw new ArgumentException("Integration evidence contains an invalid Git object ID.");
        }
        if (!IsSha256(messageHash))
            throw new ArgumentException("Integration evidence contains an invalid message hash.", nameof(messageHash));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, IntegrationIdentityDomain);
        Append(hash, decisionOperationId.ToString("N"));
        Append(hash, baseHeadSha.ToLowerInvariant());
        Append(hash, sourceCommitSha.ToLowerInvariant());
        Append(hash, integrationHeadSha.ToLowerInvariant());
        Append(hash, treeSha.ToLowerInvariant());
        Append(hash, messageHash.ToLowerInvariant());
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static bool IsFullObjectId(string? value) =>
        value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    public static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ValidateWellFormedUtf16(path, nameof(path));
        if (Path.IsPathRooted(path) || path.Any(char.IsControl))
            throw new ArgumentException("Approval evidence paths must be safe relative paths.", nameof(path));
        var normalized = path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (normalized.Length == 0 || normalized.Length > 4096 ||
            normalized.Split('/', StringSplitOptions.None).Any(segment => segment.Length == 0 || segment is "." or ".."))
            throw new ArgumentException("Approval evidence path contains an unsafe segment.", nameof(path));
        return normalized;
    }

    private static void ValidateWellFormedUtf16(string value, string parameterName)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (!char.IsSurrogate(character)) continue;
            if (!char.IsHighSurrogate(character) ||
                index + 1 >= value.Length ||
                !char.IsLowSurrogate(value[index + 1]))
            {
                throw new ArgumentException(
                    "Approval Git evidence requires well-formed UTF-16 text.",
                    parameterName);
            }
            index++;
        }
    }

    private static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void Append(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}
