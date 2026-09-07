using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Verified identity of one host executable. <see cref="Path"/> is dispatch-only and must never be
/// persisted or logged; durable contracts use only the path/content digests and length.
/// </summary>
public sealed record HostExecutableIdentity(
    string ExecutableName,
    string Path,
    string PathSha256,
    string ContentSha256,
    long Length);

public interface IHostExecutableIdentityProvider
{
    HostExecutableIdentity ResolveAndVerify(string executable);
}

/// <summary>
/// Resolves each logical host executable once, outside the command working directory, then verifies
/// the same absolute path and content before every dispatch or fingerprint computation.
/// </summary>
public sealed class HostExecutableIdentityProvider : IHostExecutableIdentityProvider
{
    internal const long MaximumExecutableLengthBytes =
        CommandTargetEnvironmentContractProtocol.MaximumHostExecutableLengthBytes;

    private readonly IReadOnlyDictionary<string, string> _configuredPaths;
    private readonly Func<string?> _pathSource;
    private readonly ConcurrentDictionary<string, Lazy<HostExecutableIdentity>> _identities =
        new(StringComparer.OrdinalIgnoreCase);

    public HostExecutableIdentityProvider(AgentExecutionOptions options)
        : this(options, () => Environment.GetEnvironmentVariable("PATH"))
    {
    }

    internal HostExecutableIdentityProvider(
        AgentExecutionOptions options,
        Func<string?> pathSource)
    {
        ArgumentNullException.ThrowIfNull(options);
        _pathSource = pathSource ?? throw new ArgumentNullException(nameof(pathSource));
        if (!AgentExecutionOptions.IsValidHostExecutablePathConfiguration(options.HostExecutablePaths))
            throw new InvalidOperationException("AgentExecution host executable path configuration is invalid.");

        _configuredPaths = options.HostExecutablePaths.ToDictionary(
            pair => pair.Key.ToLowerInvariant(),
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    public HostExecutableIdentity ResolveAndVerify(string executable)
    {
        var executableName = NormalizeExecutableName(executable);
        HostExecutableIdentity expected;
        try
        {
            expected = _identities.GetOrAdd(
                executableName,
                static (name, provider) => new Lazy<HostExecutableIdentity>(
                    () => provider.ResolveInitialIdentity(name),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                this).Value;
        }
        catch (Exception exception) when (IsVerificationFailure(exception))
        {
            throw VerificationFailed(executableName);
        }

        HostExecutableIdentity current;
        try
        {
            current = ReadStableIdentity(executableName, expected.Path);
        }
        catch (Exception exception) when (IsVerificationFailure(exception))
        {
            throw VerificationFailed(executableName);
        }

        if (!IdentityEquals(expected, current))
            throw VerificationFailed(executableName);
        return expected;
    }

    private HostExecutableIdentity ResolveInitialIdentity(string executableName)
    {
        var path = _configuredPaths.TryGetValue(executableName, out var configuredPath)
            ? configuredPath
            : ResolveFromPath(executableName);
        return ReadStableIdentity(executableName, path);
    }

    private string ResolveFromPath(string executableName)
    {
        var pathValue = _pathSource();
        if (string.IsNullOrWhiteSpace(pathValue))
            throw VerificationFailed(executableName);

        foreach (var rawDirectory in pathValue.Split(Path.PathSeparator))
        {
            var directory = rawDirectory.Trim();
            if (directory.Length >= 2 && directory[0] == '"' && directory[^1] == '"')
                directory = directory[1..^1];
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
                continue;

            string candidate;
            try
            {
                candidate = Path.GetFullPath(Path.Combine(
                    directory,
                    OperatingSystem.IsWindows() ? executableName + ".exe" : executableName));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (AgentExecutionOptions.IsCanonicalAbsoluteHostExecutablePath(executableName, candidate) &&
                File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw VerificationFailed(executableName);
    }

    private static HostExecutableIdentity ReadStableIdentity(string executableName, string path)
    {
        if (!AgentExecutionOptions.IsCanonicalAbsoluteHostExecutablePath(executableName, path))
            throw VerificationFailed(executableName);
        EnsureExecutablePermission(path, executableName);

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
            throw VerificationFailed(executableName);
        }

        var pathDigestInput = OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path;
        var pathSha256 = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(pathDigestInput))).ToLowerInvariant();
        return new HostExecutableIdentity(
            executableName,
            path,
            pathSha256,
            first.Sha256,
            first.Length);
    }

    private static void EnsureExecutablePermission(string path, string executableName)
    {
        if (OperatingSystem.IsWindows())
            return;

        var mode = File.GetUnixFileMode(path);
        const UnixFileMode executableBits =
            UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        if ((mode & executableBits) == 0)
            throw VerificationFailed(executableName);
    }

    private static string NormalizeExecutableName(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable) ||
            Path.IsPathRooted(executable) ||
            executable.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '\\', '/']) >= 0)
        {
            throw new InvalidOperationException("Host executable name is invalid.");
        }

        var extension = Path.GetExtension(executable);
        if (extension.Length > 0 && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Host executable name is invalid.");
        var executableName = Path.GetFileNameWithoutExtension(executable);
        if (!AgentExecutionOptions.IsValidHostExecutableName(executableName))
            throw new InvalidOperationException("Host executable name is invalid.");
        return executableName.ToLowerInvariant();
    }

    private static bool IdentityEquals(HostExecutableIdentity left, HostExecutableIdentity right) =>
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

    private static InvalidOperationException VerificationFailed(string executableName) =>
        new($"Host executable identity verification failed for '{executableName}'.");
}
