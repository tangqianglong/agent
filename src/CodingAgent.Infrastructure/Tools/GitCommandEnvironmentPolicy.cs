using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>
/// Builds and validates the only environment profile authorized for host-side Git execution.
/// The profile fixes every environment name and security-sensitive value; commit identity and a
/// process-private temporary index are the only reviewed variant.
/// </summary>
internal static class GitCommandEnvironmentPolicy
{
    private const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const int MaxPolicyRoots = 256;
    private const int MaxCleanupAttempts = 6;
    private const int CleanupRetryDelayMilliseconds = 5;
    private const string PolicyNamespaceDirectoryName = "coding-agent-v3";
    private const string PolicyParentDirectoryName = "git-environment";

    private static readonly long CurrentProcessStartUtcTicks = GetCurrentProcessStartUtcTicks();

    private static readonly string[] CommitIdentityKeys =
    [
        "GIT_AUTHOR_NAME",
        "GIT_AUTHOR_EMAIL",
        "GIT_COMMITTER_NAME",
        "GIT_COMMITTER_EMAIL"
    ];

    private static readonly Lazy<PolicyPaths> Paths = new(CreatePolicyPaths);

    public static IReadOnlyDictionary<string, string?> CreateEnvironment(
        IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var paths = Paths.Value;
        EnsurePolicyPathsAreSafe(paths);
        var environment = CreateBaseEnvironment(paths);
        if (overrides is not null)
        {
            foreach (var pair in overrides)
                environment[pair.Key] = pair.Value;
        }

        if (!IsAuthorized(environment))
            throw new InvalidOperationException("The generated Git command environment violates git-hardened/v1.");
        return environment;
    }

    public static string CreateTemporaryIndexPath()
    {
        var paths = Paths.Value;
        EnsurePolicyPathsAreSafe(paths);
        return Path.Combine(paths.Indexes, $"{Guid.NewGuid():N}.index");
    }

    public static bool IsAuthorized(IReadOnlyDictionary<string, string?>? environment)
    {
        if (environment is null)
            return false;

        try
        {
            var paths = Paths.Value;
            EnsurePolicyPathsAreSafe(paths);
            if (environment.Any(pair =>
                    pair.Key.Length == 0 ||
                    pair.Key.Contains('=') ||
                    pair.Key.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
                    pair.Value?.IndexOfAny(['\0', '\r', '\n']) >= 0))
                return false;

            var expected = CreateBaseEnvironment(paths);
            var hasAnyCommitIdentity = CommitIdentityKeys.Any(environment.ContainsKey);
            var allowedKeys = hasAnyCommitIdentity
                ? expected.Keys.Concat(CommitIdentityKeys).ToHashSet(StringComparer.Ordinal)
                : expected.Keys.ToHashSet(StringComparer.Ordinal);
            if (environment.Count != allowedKeys.Count ||
                !environment.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(allowedKeys))
                return false;

            foreach (var (name, expectedValue) in expected)
            {
                if (name == "GIT_INDEX_FILE")
                    continue;
                if (!environment.TryGetValue(name, out var actualValue) ||
                    !ValuesEqual(name, actualValue, expectedValue))
                    return false;
            }

            if (!environment.TryGetValue("GIT_INDEX_FILE", out var indexPath))
                return false;
            if (!hasAnyCommitIdentity)
                return indexPath is null;

            if (!CommitIdentityKeys.All(environment.ContainsKey) ||
                environment["GIT_AUTHOR_NAME"] != "Coding Agent" ||
                environment["GIT_AUTHOR_EMAIL"] != "coding-agent@localhost.invalid" ||
                environment["GIT_COMMITTER_NAME"] != "Coding Agent" ||
                environment["GIT_COMMITTER_EMAIL"] != "coding-agent@localhost.invalid")
                return false;

            // Ordinary `git commit` uses the worktree index and still needs a deterministic
            // identity because the hardened environment deliberately hides ambient Git config.
            // commit-tree operations supply a private temporary index and retain its custody check.
            return indexPath is null || IsAuthorizedIndexPath(paths, indexPath);
        }
        catch (Exception exception) when (exception is
                   ArgumentException or
                   DirectoryNotFoundException or
                   FileNotFoundException or
                   IOException or
                   NotSupportedException or
                   System.Security.SecurityException or
                   UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static Dictionary<string, string?> CreateBaseEnvironment(PolicyPaths paths) =>
        new(StringComparer.Ordinal)
        {
            ["HOME"] = paths.Home,
            ["USERPROFILE"] = paths.Home,
            ["XDG_CONFIG_HOME"] = paths.Home,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = paths.EmptyGlobalConfig,
            ["GIT_ATTR_NOSYSTEM"] = "1",
            ["GIT_CONFIG_COUNT"] = "7",
            ["GIT_CONFIG_KEY_0"] = "core.hooksPath",
            ["GIT_CONFIG_VALUE_0"] = paths.EmptyHooks,
            ["GIT_CONFIG_KEY_1"] = "core.fsmonitor",
            ["GIT_CONFIG_VALUE_1"] = "false",
            ["GIT_CONFIG_KEY_2"] = "commit.gpgSign",
            ["GIT_CONFIG_VALUE_2"] = "false",
            ["GIT_CONFIG_KEY_3"] = "core.attributesFile",
            ["GIT_CONFIG_VALUE_3"] = paths.EmptyAttributes,
            ["GIT_CONFIG_KEY_4"] = "credential.helper",
            ["GIT_CONFIG_VALUE_4"] = string.Empty,
            ["GIT_CONFIG_KEY_5"] = "protocol.file.allow",
            ["GIT_CONFIG_VALUE_5"] = "never",
            ["GIT_CONFIG_KEY_6"] = "protocol.ext.allow",
            ["GIT_CONFIG_VALUE_6"] = "never",
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GCM_INTERACTIVE"] = "Never",
            ["GIT_PAGER"] = "cat",
            ["GIT_EDITOR"] = "true",
            ["GIT_OPTIONAL_LOCKS"] = "1",
            ["GIT_DIR"] = null,
            ["GIT_WORK_TREE"] = null,
            ["GIT_INDEX_FILE"] = null,
            ["GIT_COMMON_DIR"] = null,
            ["GIT_OBJECT_DIRECTORY"] = null,
            ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = null,
            ["GIT_NAMESPACE"] = null,
            ["GIT_QUARANTINE_PATH"] = null,
            ["GIT_SHALLOW_FILE"] = null,
            ["GIT_CEILING_DIRECTORIES"] = null,
            ["GIT_DISCOVERY_ACROSS_FILESYSTEM"] = null,
            ["GIT_EXTERNAL_DIFF"] = null,
            ["GIT_TRACE"] = null,
            ["GIT_TRACE2"] = null,
            ["GIT_TRACE2_EVENT"] = null,
            ["GIT_TRACE_PACKET"] = null,
            ["GIT_TRACE_CURL"] = null
        };

    private static bool ValuesEqual(string name, string? actual, string? expected)
    {
        if (name is "HOME" or "USERPROFILE" or "XDG_CONFIG_HOME" or
            "GIT_CONFIG_GLOBAL" or "GIT_CONFIG_VALUE_0" or "GIT_CONFIG_VALUE_3")
        {
            if (actual is null || expected is null)
                return actual is null && expected is null;
            return Path.GetFullPath(actual).Equals(
                Path.GetFullPath(expected),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        return string.Equals(actual, expected, StringComparison.Ordinal);
    }

    private static bool IsAuthorizedIndexPath(PolicyPaths paths, string? indexPath)
    {
        if (string.IsNullOrWhiteSpace(indexPath))
            return false;
        var normalized = Path.GetFullPath(indexPath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(normalized), paths.Indexes, comparison) ||
            !IsCanonicalIndexFileName(Path.GetFileName(normalized)))
            return false;

        EnsureRegularIndexArtifactOrMissing(paths, normalized);
        return true;
    }

    private static bool IsCanonicalIndexFileName(string fileName)
    {
        const string suffix = ".index";
        if (fileName.Length != 32 + suffix.Length || !fileName.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        foreach (var character in fileName.AsSpan(0, 32))
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    private static PolicyPaths CreatePolicyPaths()
    {
        var policyNamespace = Path.GetFullPath(
            Path.Combine(Path.GetTempPath(), PolicyNamespaceDirectoryName));
        var policyParent = Path.GetFullPath(Path.Combine(policyNamespace, PolicyParentDirectoryName));
        var windowsOwnerSid = OperatingSystem.IsWindows() ? GetCurrentWindowsOwnerSid() : null;
        EnsureOrCreatePrivateDirectory(policyNamespace, windowsOwnerSid);
        EnsureOrCreatePrivateDirectory(policyParent, windowsOwnerSid);
        ReapStalePolicyRoots(policyParent, windowsOwnerSid);

        var rootName = string.Create(
            CultureInfo.InvariantCulture,
            $"{Environment.ProcessId}-{CurrentProcessStartUtcTicks:x16}-{Guid.NewGuid():N}");
        var paths = CreatePolicyPathsForRoot(Path.Combine(policyParent, rootName), windowsOwnerSid);
        try
        {
            CreatePrivateDirectory(paths.Root, windowsOwnerSid);
            CreatePrivateDirectory(paths.Home, windowsOwnerSid);
            CreatePrivateDirectory(paths.EmptyHooks, windowsOwnerSid);
            CreatePrivateDirectory(paths.Indexes, windowsOwnerSid);
            CreateEmptyPrivateFile(paths.EmptyGlobalConfig, windowsOwnerSid);
            CreateEmptyPrivateFile(paths.EmptyAttributes, windowsOwnerSid);
            EnsurePolicyPathsAreSafe(paths);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => TryCleanupPolicyPaths(paths);
            return paths;
        }
        catch
        {
            TryCleanupPolicyPaths(paths, requireComplete: false, validateAllIndexSecurity: true);
            throw;
        }
    }

    private static PolicyPaths CreatePolicyPathsForRoot(string root, string? windowsOwnerSid)
    {
        var normalizedRoot = Path.GetFullPath(root);
        return new PolicyPaths(
            normalizedRoot,
            Path.GetFullPath(Path.Combine(normalizedRoot, "home")),
            Path.GetFullPath(Path.Combine(normalizedRoot, "empty-hooks")),
            Path.GetFullPath(Path.Combine(normalizedRoot, "indexes")),
            Path.GetFullPath(Path.Combine(normalizedRoot, "empty-gitconfig")),
            Path.GetFullPath(Path.Combine(normalizedRoot, "empty-gitattributes")),
            windowsOwnerSid);
    }

    private static void EnsureOrCreatePrivateDirectory(string path, string? windowsOwnerSid)
    {
        if (File.Exists(path))
            throw new IOException("The hardened Git policy parent is not a directory.");

        if (!Directory.Exists(path))
        {
            try
            {
                CreatePrivateDirectory(path, windowsOwnerSid);
            }
            catch (IOException) when (Directory.Exists(path))
            {
                // Another process using the same OS identity won the parent-directory creation race.
            }
        }

        SafePathGuard.ValidateExistingDirectory(path);
        EnsurePrivateDirectorySecurity(path, windowsOwnerSid);
    }

    internal static int ReapStalePolicyRootsForTesting(string policyParent)
    {
        var normalizedParent = SafePathGuard.ValidateExistingDirectory(policyParent);
        var windowsOwnerSid = OperatingSystem.IsWindows() ? GetCurrentWindowsOwnerSid() : null;
        EnsurePrivateDirectorySecurity(normalizedParent, windowsOwnerSid);
        return ReapStalePolicyRoots(normalizedParent, windowsOwnerSid);
    }

    private static int ReapStalePolicyRoots(string policyParent, string? windowsOwnerSid)
    {
        SafePathGuard.ValidateExistingDirectory(policyParent);
        EnsurePrivateDirectorySecurity(policyParent, windowsOwnerSid);
        var entries = Directory.EnumerateFileSystemEntries(policyParent)
            .Take(MaxPolicyRoots + 1)
            .ToArray();
        if (entries.Length > MaxPolicyRoots)
            throw new UnauthorizedAccessException("The hardened Git policy parent exceeds its root limit.");

        var reaped = 0;
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (!TryParsePolicyRootName(name, out var processId, out var processStartUtcTicks))
                throw new UnauthorizedAccessException("The hardened Git policy parent contains an unexpected entry.");

            if (!TryValidatePolicyRootForReaping(policyParent, entry, windowsOwnerSid))
                continue;

            var ownerState = GetPolicyRootOwnerState(processId, processStartUtcTicks);
            if (ownerState != PolicyRootOwnerState.Stale)
                continue;

            var paths = CreatePolicyPathsForRoot(entry, windowsOwnerSid);
            if (!TryCleanupPolicyPaths(paths, requireComplete: false, validateAllIndexSecurity: true))
                throw new UnauthorizedAccessException("A stale hardened Git policy root failed safe cleanup.");
            reaped++;
        }

        return reaped;
    }

    private static bool TryValidatePolicyRootForReaping(
        string policyParent,
        string entry,
        string? windowsOwnerSid)
    {
        try
        {
            SafePathGuard.EnsureContainedPath(policyParent, entry, targetMustExist: false);
            if (!TryGetExistingAttributes(entry, out var attributes))
            {
                EnsurePolicyParentRemainsSafe(policyParent, windowsOwnerSid);
                return false;
            }

            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException("The hardened Git policy root must be a regular directory.");
            }
            EnsurePrivateDirectorySecurity(entry, windowsOwnerSid);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            EnsurePolicyParentRemainsSafe(policyParent, windowsOwnerSid);
            if (IsDefinitelyMissing(entry))
                return false;
            throw new UnauthorizedAccessException(
                "The hardened Git policy root changed while it was being validated.",
                exception);
        }
    }

    private static void EnsurePolicyParentRemainsSafe(string policyParent, string? windowsOwnerSid)
    {
        SafePathGuard.ValidateExistingDirectory(policyParent);
        EnsurePrivateDirectorySecurity(policyParent, windowsOwnerSid);
    }

    private static bool TryParsePolicyRootName(
        string name,
        out int processId,
        out long processStartUtcTicks)
    {
        processId = 0;
        processStartUtcTicks = 0;
        ulong ticks = 0;
        Guid instanceId = default;
        var parts = name.Split('-', StringSplitOptions.None);
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out processId) ||
            processId <= 0 ||
            !parts[0].Equals(processId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            parts[1].Length != 16 ||
            !IsLowerHex(parts[1]) ||
            !ulong.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ticks) ||
            ticks > (ulong)DateTime.MaxValue.Ticks ||
            !Guid.TryParseExact(parts[2], "N", out instanceId) ||
            !parts[2].Equals(instanceId.ToString("N"), StringComparison.Ordinal))
        {
            processId = 0;
            return false;
        }

        processStartUtcTicks = checked((long)ticks);
        return true;
    }

    private static PolicyRootOwnerState GetPolicyRootOwnerState(int processId, long processStartUtcTicks)
    {
        if (processId == Environment.ProcessId)
        {
            return processStartUtcTicks == CurrentProcessStartUtcTicks
                ? PolicyRootOwnerState.Live
                : PolicyRootOwnerState.Stale;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
                return PolicyRootOwnerState.Stale;
            return process.StartTime.ToUniversalTime().Ticks == processStartUtcTicks
                ? PolicyRootOwnerState.Live
                : PolicyRootOwnerState.Stale;
        }
        catch (ArgumentException)
        {
            return PolicyRootOwnerState.Stale;
        }
        catch (InvalidOperationException)
        {
            return PolicyRootOwnerState.Stale;
        }
        catch (Exception exception) when (exception is Win32Exception or NotSupportedException)
        {
            return PolicyRootOwnerState.Unknown;
        }
    }

    private static long GetCurrentProcessStartUtcTicks()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private static bool IsLowerHex(string value)
    {
        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    private static void CreatePrivateDirectory(string path, string? windowsOwnerSid)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException("The hardened Git policy path already exists.");

        if (OperatingSystem.IsWindows())
        {
            CreatePrivateWindowsDirectory(path, windowsOwnerSid!);
            return;
        }

        Directory.CreateDirectory(path, PrivateDirectoryMode);
        File.SetUnixFileMode(path, PrivateDirectoryMode);
    }

    private static void CreateEmptyPrivateFile(string path, string? windowsOwnerSid)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.Read
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFileMode;

        using (new FileStream(path, options)) { }
        if (OperatingSystem.IsWindows())
            SetPrivateWindowsFileSecurity(path, windowsOwnerSid!);
        else
            File.SetUnixFileMode(path, PrivateFileMode);
    }

    private static void EnsurePolicyPathsAreSafe(
        PolicyPaths paths,
        bool validateAllIndexSecurity = false)
    {
        var root = SafePathGuard.ValidateExistingDirectory(paths.Root);
        EnsurePrivateDirectorySecurity(root, paths.WindowsOwnerSid);
        foreach (var directory in new[] { paths.Home, paths.EmptyHooks, paths.Indexes })
        {
            SafePathGuard.EnsureContainedPath(root, directory, targetMustExist: true);
            SafePathGuard.ValidateExistingDirectory(directory);
            EnsurePrivateDirectorySecurity(directory, paths.WindowsOwnerSid);
        }

        EnsureExpectedRootEntries(paths);
        EnsureEmptyRegularFile(root, paths.EmptyGlobalConfig, paths.WindowsOwnerSid);
        EnsureEmptyRegularFile(root, paths.EmptyAttributes, paths.WindowsOwnerSid);
        EnsureEmptyDirectory(paths.Home, "home");
        EnsureEmptyDirectory(paths.EmptyHooks, "hooks");
        EnsureIndexArtifactsAreSafe(paths, validateAllIndexSecurity);
    }

    private static void EnsureExpectedRootEntries(PolicyPaths paths)
    {
        var expected = CreateExpectedRootEntrySet(paths);
        var actual = Directory.EnumerateFileSystemEntries(paths.Root)
            .Select(Path.GetFullPath)
            .ToArray();
        if (actual.Length != expected.Count || actual.Any(path => !expected.Contains(path)))
            throw new UnauthorizedAccessException("The hardened Git policy root contains an unexpected entry.");
    }

    private static HashSet<string> CreateExpectedRootEntrySet(PolicyPaths paths) =>
        new(
            [
                paths.Home,
                paths.EmptyHooks,
                paths.Indexes,
                paths.EmptyGlobalConfig,
                paths.EmptyAttributes
            ],
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static void EnsureEmptyDirectory(string path, string purpose)
    {
        if (Directory.EnumerateFileSystemEntries(path).Any())
            throw new UnauthorizedAccessException($"The hardened Git {purpose} directory must remain empty.");
    }

    private static void EnsureIndexArtifactsAreSafe(PolicyPaths paths, bool validateAllIndexSecurity)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(paths.Indexes))
        {
            if (!IsCanonicalIndexArtifactFileName(Path.GetFileName(path)))
                throw new UnauthorizedAccessException("The hardened Git index directory contains an unexpected entry.");
            if (validateAllIndexSecurity)
                EnsureRegularIndexArtifactOrMissing(paths, path);
            else
                EnsureRegularIndexArtifactShapeOrMissing(paths, path);
        }
    }

    private static void EnsureEmptyRegularFile(string root, string path, string? windowsOwnerSid)
    {
        SafePathGuard.EnsureContainedPath(root, path, targetMustExist: true);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            new FileInfo(path).Length != 0)
            throw new UnauthorizedAccessException("The hardened Git configuration file must be empty and regular.");
        EnsurePrivateFileSecurity(path, windowsOwnerSid);
    }

    private static void EnsureRegularIndexArtifactShapeOrMissing(PolicyPaths paths, string path)
    {
        try
        {
            SafePathGuard.EnsureContainedPath(paths.Indexes, path, targetMustExist: false);
            EnsureRegularIndexArtifactAttributes(File.GetAttributes(path));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            RevalidateIndexDirectoryAfterBenignTurnover(paths);
        }
    }

    private static void EnsureRegularIndexArtifactOrMissing(PolicyPaths paths, string path)
    {
        try
        {
            SafePathGuard.EnsureContainedPath(paths.Indexes, path, targetMustExist: false);
            if (OperatingSystem.IsWindows())
            {
                using var stream = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete
                });
                EnsureRegularIndexArtifactAttributes(File.GetAttributes(stream.SafeFileHandle));
                EnsurePrivateWindowsIndexArtifact(stream, paths.WindowsOwnerSid!);
                return;
            }

            EnsureRegularIndexArtifactAttributes(File.GetAttributes(path));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            RevalidateIndexDirectoryAfterBenignTurnover(paths);
        }
    }

    private static void RevalidateIndexDirectoryAfterBenignTurnover(PolicyPaths paths)
    {
        // Git atomically renames and deletes canonical index and lock files. Another in-process command may
        // therefore observe an entry in the directory snapshot after it has disappeared. Revalidate the
        // protected parent before accepting that benign race; all other failures remain fail closed.
        SafePathGuard.ValidateExistingDirectory(paths.Indexes);
        EnsurePrivateDirectorySecurity(paths.Indexes, paths.WindowsOwnerSid);
    }

    private static void EnsureRegularIndexArtifactAttributes(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new UnauthorizedAccessException("The hardened Git index artifact must be a regular file.");
    }

    private static void EnsurePrivateDirectorySecurity(string path, string? windowsOwnerSid)
    {
        if (OperatingSystem.IsWindows())
        {
            EnsurePrivateWindowsDirectory(path, windowsOwnerSid!);
            return;
        }

        if (File.GetUnixFileMode(path) != PrivateDirectoryMode)
            throw new UnauthorizedAccessException("The hardened Git directory permissions must remain 0700.");
    }

    private static void EnsurePrivateFileSecurity(string path, string? windowsOwnerSid)
    {
        if (OperatingSystem.IsWindows())
        {
            EnsurePrivateWindowsFile(path, windowsOwnerSid!);
            return;
        }

        if (File.GetUnixFileMode(path) != PrivateFileMode)
            throw new UnauthorizedAccessException("The hardened Git file permissions must remain 0600.");
    }

    private static bool IsCanonicalIndexArtifactFileName(string fileName) =>
        IsCanonicalIndexFileName(fileName) ||
        fileName.EndsWith(".lock", StringComparison.Ordinal) &&
        IsCanonicalIndexFileName(fileName[..^".lock".Length]);

    private static bool TryCleanupPolicyPaths(
        PolicyPaths paths,
        bool requireComplete = true,
        bool validateAllIndexSecurity = true)
    {
        for (var attempt = 0; attempt < MaxCleanupAttempts; attempt++)
        {
            if (TryCleanupPolicyPathsOnce(paths, requireComplete, validateAllIndexSecurity))
                return true;
            if (attempt + 1 < MaxCleanupAttempts)
                Thread.Sleep((attempt + 1) * CleanupRetryDelayMilliseconds);
        }
        return false;
    }

    private static bool TryCleanupPolicyPathsOnce(
        PolicyPaths paths,
        bool requireComplete,
        bool validateAllIndexSecurity)
    {
        try
        {
            if (!TryGetExistingAttributes(paths.Root, out _))
                return true;

            if (requireComplete)
                EnsurePolicyPathsAreSafe(paths, validateAllIndexSecurity);
            else
                EnsurePartialPolicyPathsAreSafeForCleanup(paths, validateAllIndexSecurity);

            if (TryGetExistingAttributes(paths.Indexes, out _))
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(paths.Indexes))
                    File.Delete(path);
            }
            File.Delete(paths.EmptyGlobalConfig);
            File.Delete(paths.EmptyAttributes);
            TryDeleteDirectory(paths.Home);
            TryDeleteDirectory(paths.EmptyHooks);
            TryDeleteDirectory(paths.Indexes);
            TryDeleteDirectory(paths.Root);
            return IsDefinitelyMissing(paths.Root);
        }
        catch (Exception exception) when (exception is
                   ArgumentException or
                   DirectoryNotFoundException or
                   FileNotFoundException or
                   IOException or
                   NotSupportedException or
                   System.Security.SecurityException or
                   UnauthorizedAccessException)
        {
            // Cleanup is deliberately best-effort. Unsafe or drifted trees are preserved for forensics.
            // Only explicit not-found results count as success; access-denied and ambiguous I/O stay fail closed.
            return IsDefinitelyMissing(paths.Root);
        }
    }

    private static bool TryGetExistingAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    private static bool IsDefinitelyMissing(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is
                   ArgumentException or
                   IOException or
                   NotSupportedException or
                   System.Security.SecurityException or
                   UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void EnsurePartialPolicyPathsAreSafeForCleanup(
        PolicyPaths paths,
        bool validateAllIndexSecurity)
    {
        var root = SafePathGuard.ValidateExistingDirectory(paths.Root);
        EnsurePrivateDirectorySecurity(root, paths.WindowsOwnerSid);
        var expected = CreateExpectedRootEntrySet(paths);
        var actual = Directory.EnumerateFileSystemEntries(root)
            .Select(Path.GetFullPath)
            .ToArray();
        if (actual.Length > expected.Count || actual.Any(path => !expected.Contains(path)))
            throw new UnauthorizedAccessException("The hardened Git policy root contains an unexpected entry.");

        var actualSet = actual.ToHashSet(expected.Comparer);
        foreach (var directory in new[] { paths.Home, paths.EmptyHooks, paths.Indexes })
        {
            if (!actualSet.Contains(directory))
                continue;
            SafePathGuard.EnsureContainedPath(root, directory, targetMustExist: true);
            SafePathGuard.ValidateExistingDirectory(directory);
            EnsurePrivateDirectorySecurity(directory, paths.WindowsOwnerSid);
        }

        if (actualSet.Contains(paths.Home))
            EnsureEmptyDirectory(paths.Home, "home");
        if (actualSet.Contains(paths.EmptyHooks))
            EnsureEmptyDirectory(paths.EmptyHooks, "hooks");
        if (actualSet.Contains(paths.Indexes))
            EnsureIndexArtifactsAreSafe(paths, validateAllIndexSecurity);
        if (actualSet.Contains(paths.EmptyGlobalConfig))
            EnsureEmptyRegularFile(root, paths.EmptyGlobalConfig, paths.WindowsOwnerSid);
        if (actualSet.Contains(paths.EmptyAttributes))
            EnsureEmptyRegularFile(root, paths.EmptyAttributes, paths.WindowsOwnerSid);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // Another process may have completed cleanup after this process validated the same stale root.
        }
    }

    [SupportedOSPlatform("windows")]
    private static string GetCurrentWindowsOwnerSid() =>
        WindowsIdentity.GetCurrent().User?.Value ??
        throw new InvalidOperationException("The current Windows process identity does not have an owner SID.");

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<SecurityIdentifier> GetApprovedWindowsSids(string ownerSid)
    {
        var sids = new[]
        {
            new SecurityIdentifier(ownerSid),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        return sids.Distinct().ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static void CreatePrivateWindowsDirectory(string path, string ownerSid)
    {
        var security = new DirectorySecurity();
        ConfigurePrivateWindowsSecurity(security, ownerSid, isDirectory: true);
        security.CreateDirectory(path);
    }

    [SupportedOSPlatform("windows")]
    private static void SetPrivateWindowsFileSecurity(string path, string ownerSid)
    {
        var security = new FileSecurity();
        ConfigurePrivateWindowsSecurity(security, ownerSid, isDirectory: false);
        new FileInfo(path).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static void ConfigurePrivateWindowsSecurity(
        FileSystemSecurity security,
        string ownerSid,
        bool isDirectory)
    {
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in GetApprovedWindowsSids(ownerSid))
        {
            var rule = isDirectory
                ? new FileSystemAccessRule(
                    sid,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow)
                : new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow);
            security.AddAccessRule(rule);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsDirectory(string path, string ownerSid) =>
        EnsurePrivateWindowsSecurity(
            new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
            ownerSid,
            isDirectory: true,
            requireProtectedRules: true);

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsFile(string path, string ownerSid) =>
        EnsurePrivateWindowsSecurity(
            new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
            ownerSid,
            isDirectory: false,
            requireProtectedRules: true);

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsIndexArtifact(FileStream stream, string ownerSid) =>
        EnsurePrivateWindowsSecurity(
            stream.GetAccessControl(),
            ownerSid,
            isDirectory: false,
            requireProtectedRules: false);

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsSecurity(
        FileSystemSecurity security,
        string ownerSid,
        bool isDirectory,
        bool requireProtectedRules)
    {
        var approved = GetApprovedWindowsSids(ownerSid)
            .Select(sid => sid.Value)
            .ToHashSet(StringComparer.Ordinal);
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !owner.Value.Equals(ownerSid, StringComparison.Ordinal) ||
            requireProtectedRules && !security.AreAccessRulesProtected)
        {
            throw new UnauthorizedAccessException("The hardened Git Windows owner or DACL protection drifted.");
        }

        var rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        if (rules.Length != approved.Count)
            throw new UnauthorizedAccessException("The hardened Git Windows DACL contains an unexpected rule.");

        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            var sid = ((SecurityIdentifier)rule.IdentityReference).Value;
            if (!approved.Contains(sid) ||
                !observed.Add(sid) ||
                rule.AccessControlType != AccessControlType.Allow ||
                rule.FileSystemRights != FileSystemRights.FullControl ||
                requireProtectedRules && rule.IsInherited ||
                requireProtectedRules && rule.PropagationFlags != PropagationFlags.None ||
                requireProtectedRules && rule.InheritanceFlags != (isDirectory
                    ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
                    : InheritanceFlags.None))
            {
                throw new UnauthorizedAccessException("The hardened Git Windows DACL contains an unsafe rule.");
            }
        }
    }

    private enum PolicyRootOwnerState
    {
        Live,
        Stale,
        Unknown
    }

    private sealed record PolicyPaths(
        string Root,
        string Home,
        string EmptyHooks,
        string Indexes,
        string EmptyGlobalConfig,
        string EmptyAttributes,
        string? WindowsOwnerSid);

}
