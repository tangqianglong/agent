using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Verified identity of the Docker CLI. <see cref="Path"/> is dispatch-only and must never be
/// persisted or logged; durable contracts use only the logical name, path/content digests, and length.
/// </summary>
public sealed record DockerExecutableIdentity(
    string ExecutableName,
    string Path,
    string PathSha256,
    string ContentSha256,
    long Length);

public interface IDockerExecutableIdentityProvider
{
    DockerExecutableIdentity ResolveAndVerify();
}

/// <summary>
/// Freezes the configured canonical Docker CLI path and bytes on first use, then verifies the same
/// identity before every fingerprint, daemon probe, command dispatch, reconciliation, or cleanup.
/// </summary>
public sealed class DockerExecutableIdentityProvider : IDockerExecutableIdentityProvider
{
    internal const long MaximumExecutableLengthBytes =
        CommandTargetEnvironmentContractProtocol.MaximumHostExecutableLengthBytes;

    private const string ExecutableName = "docker";
    private readonly string _configuredPath;
    private readonly Lazy<DockerExecutableIdentity> _identity;

    public DockerExecutableIdentityProvider(AgentExecutionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _configuredPath = options.DockerExecutable;
        _identity = new Lazy<DockerExecutableIdentity>(
            ResolveInitialIdentity,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public DockerExecutableIdentity ResolveAndVerify()
    {
        DockerExecutableIdentity expected;
        try
        {
            expected = _identity.Value;
        }
        catch (Exception exception) when (IsVerificationFailure(exception))
        {
            throw VerificationFailed();
        }

        DockerExecutableIdentity current;
        try
        {
            current = ReadStableIdentity(expected.Path);
        }
        catch (Exception exception) when (IsVerificationFailure(exception))
        {
            throw VerificationFailed();
        }

        if (!IdentityEquals(expected, current))
            throw VerificationFailed();
        return expected;
    }

    private DockerExecutableIdentity ResolveInitialIdentity() => ReadStableIdentity(_configuredPath);

    private static DockerExecutableIdentity ReadStableIdentity(string path)
    {
        if (!AgentExecutionOptions.IsCanonicalAbsoluteDockerExecutablePath(path))
            throw VerificationFailed();
        EnsureExecutablePermission(path);

        var first = SafeFileAccess.ComputeSha256(path, MaximumExecutableLengthBytes);
        var second = SafeFileAccess.ComputeSha256(path, MaximumExecutableLengthBytes);
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(first.CanonicalPath, path, pathComparison) ||
            !string.Equals(second.CanonicalPath, path, pathComparison) ||
            first.Length != second.Length ||
            !string.Equals(first.Sha256, second.Sha256, StringComparison.Ordinal))
        {
            throw VerificationFailed();
        }

        var pathDigestInput = OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path;
        var pathSha256 = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(pathDigestInput))).ToLowerInvariant();
        return new DockerExecutableIdentity(
            ExecutableName,
            path,
            pathSha256,
            first.Sha256,
            first.Length);
    }

    private static void EnsureExecutablePermission(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        var mode = File.GetUnixFileMode(path);
        const UnixFileMode executableBits =
            UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        if ((mode & executableBits) == 0)
            throw VerificationFailed();
    }

    private static bool IdentityEquals(DockerExecutableIdentity left, DockerExecutableIdentity right) =>
        string.Equals(left.ExecutableName, right.ExecutableName, StringComparison.Ordinal) &&
        string.Equals(left.Path, right.Path, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal) &&
        string.Equals(left.PathSha256, right.PathSha256, StringComparison.Ordinal) &&
        string.Equals(left.ContentSha256, right.ContentSha256, StringComparison.Ordinal) &&
        left.Length == right.Length;

    private static bool IsVerificationFailure(Exception exception) => exception is
        ArgumentException or
        InvalidOperationException or
        IOException or
        UnauthorizedAccessException or
        NotSupportedException;

    private static InvalidOperationException VerificationFailed() =>
        new("Docker executable identity verification failed.");
}
