using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Application.Abstractions;

/// <summary>
/// Produces the exact SQL application-lock resource used for explicit source identities.
/// Keep this contract in the dependency-light Application assembly so runtime and operator tools
/// cannot drift onto different lock namespaces.
/// </summary>
public static class SourceMutationLockResource
{
    public const string ExplicitPrefix = "coding-agent:source:v2:";

    public static string CreateExplicit(string sourceIdentity) =>
        ExplicitPrefix + SourceMutationIdentity.ComputeDigest(sourceIdentity);
}

/// <summary>
/// Computes the non-reversible identity persisted for a canonical repository path. The digest is
/// intentionally compatible with durable workspace checkpoints; callers must never persist the
/// clear-text path as recovery evidence.
/// </summary>
public static class RepositoryPathIdentity
{
    public static string Compute(string path)
    {
        var canonical = NormalizeCanonicalPath(path);
        if (OperatingSystem.IsWindows())
            canonical = canonical.ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static string NormalizeCanonicalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return root is not null && string.Equals(full, root, comparison)
            ? full
            : Path.TrimEndingDirectorySeparator(full);
    }
}
