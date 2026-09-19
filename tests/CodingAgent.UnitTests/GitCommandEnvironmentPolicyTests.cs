using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GitCommandEnvironmentPolicyCollection
{
    public const string Name = nameof(GitCommandEnvironmentPolicyCollection);
}

[Collection(GitCommandEnvironmentPolicyCollection.Name)]
public sealed class GitCommandEnvironmentPolicyTests
{
    [Fact]
    public void CanonicalBaseEnvironment_IsAuthorized()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void EnvironmentWithUnreviewedVariable_IsRejected()
    {
        var environment = new Dictionary<string, string?>(
            GitCommandEnvironmentPolicy.CreateEnvironment(),
            StringComparer.Ordinal)
        {
            ["LD_PRELOAD"] = "/tmp/untrusted.so"
        };

        Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void EnvironmentWithSecurityConfigurationValueDrift_IsRejected()
    {
        var environment = new Dictionary<string, string?>(
            GitCommandEnvironmentPolicy.CreateEnvironment(),
            StringComparer.Ordinal)
        {
            ["GIT_CONFIG_KEY_0"] = "core.sshCommand"
        };

        Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void CanonicalCommitIdentityWithoutTemporaryIndex_IsAuthorized()
    {
        var environment = CreateCommitEnvironment();

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        Assert.Null(environment["GIT_INDEX_FILE"]);
    }

    [Fact]
    public void CanonicalTemporaryIndexAndCommitIdentity_AreAuthorized()
    {
        var indexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        var environment = CreateCommitEnvironment(indexPath);

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void ExistingRegularTemporaryIndex_IsAuthorized()
    {
        var indexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        File.WriteAllBytes(indexPath, [1, 2, 3]);
        try
        {
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(CreateCommitEnvironment(indexPath)));
        }
        finally
        {
            File.Delete(indexPath);
        }
    }

    [Fact]
    public void CanonicalTemporaryIndexLock_IsAuthorized()
    {
        var indexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        var environment = CreateCommitEnvironment(indexPath);
        var lockPath = indexPath + ".lock";
        File.WriteAllBytes(lockPath, [1]);
        try
        {
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            File.Delete(lockPath);
        }
    }

    [Fact]
    public async Task ConcurrentCanonicalIndexTurnover_RemainsAuthorized()
    {
        var selectedIndexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        var turnoverIndexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        var lockPath = turnoverIndexPath + ".lock";
        var environment = CreateCommitEnvironment(selectedIndexPath);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() =>
        {
            started.SetResult();
            for (var attempt = 0; attempt < 500; attempt++)
            {
                File.WriteAllBytes(lockPath, [1]);
                File.Move(lockPath, turnoverIndexPath, overwrite: true);
                File.Delete(turnoverIndexPath);
                Thread.Yield();
            }
        });

        try
        {
            await started.Task;
            var checks = 0;
            while (!writer.IsCompleted || checks < 100)
            {
                Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
                checks++;
            }
            await writer;
        }
        finally
        {
            if (File.Exists(lockPath)) File.Delete(lockPath);
            if (File.Exists(turnoverIndexPath)) File.Delete(turnoverIndexPath);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void StaleCompletePolicyRoot_IsSafelyReaped()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoot = CreateSyntheticStalePolicyRoot(environment, complete: true);
        var policyParent = Directory.GetParent(staleRoot)!.FullName;

        try
        {
            var reaped = GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent);

            Assert.Equal(1, reaped);
            Assert.False(Directory.Exists(staleRoot));
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            DeleteSyntheticPolicyRoot(staleRoot);
        }
    }

    [Fact]
    public void StalePartialPolicyRoot_IsSafelyReaped()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoot = CreateSyntheticStalePolicyRoot(environment, complete: false);
        var policyParent = Directory.GetParent(staleRoot)!.FullName;

        try
        {
            var reaped = GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent);

            Assert.Equal(1, reaped);
            Assert.False(Directory.Exists(staleRoot));
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            DeleteSyntheticPolicyRoot(staleRoot);
        }
    }

    [Fact]
    public void LiveCurrentPolicyRoot_IsPreserved()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var liveRoot = Directory.GetParent(RequiredValue(environment, "HOME"))!.FullName;
        var policyParent = Directory.GetParent(liveRoot)!.FullName;

        var reaped = GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent);

        Assert.Equal(0, reaped);
        Assert.True(Directory.Exists(liveRoot));
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public async Task ConcurrentStalePolicyRootReapers_AreIdempotent()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoots = Enumerable.Range(0, 48)
            .Select(_ => CreateSyntheticStalePolicyRoot(environment, complete: false, includeHome: false))
            .ToArray();
        var policyParent = Directory.GetParent(staleRoots[0])!.FullName;
        try
        {
            var results = await Task.WhenAll(
                Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                    GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent))));

            Assert.All(staleRoots, root => Assert.False(Directory.Exists(root)));
            Assert.All(results, result => Assert.InRange(result, 0, staleRoots.Length));
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            foreach (var staleRoot in staleRoots)
                DeleteSyntheticPolicyRoot(staleRoot);
        }
    }

    [Fact]
    public void RootOnlyStalePolicyRoot_IsSafelyReaped()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoot = CreateSyntheticStalePolicyRoot(environment, complete: false, includeHome: false);
        var policyParent = Directory.GetParent(staleRoot)!.FullName;
        try
        {
            Assert.Equal(1, GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent));
            Assert.Equal(0, GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent));
            Assert.False(Directory.Exists(staleRoot));
        }
        finally
        {
            DeleteSyntheticPolicyRoot(staleRoot);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void NonEmptyKnownFileInStalePolicyRoot_IsPreservedAndFailsClosed()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoot = CreateSyntheticStalePolicyRoot(environment, complete: true);
        var config = Path.Combine(staleRoot, "empty-gitconfig");
        File.WriteAllText(config, "drift");
        try
        {
            var exception = Assert.Throws<UnauthorizedAccessException>(() =>
                GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(
                    Directory.GetParent(staleRoot)!.FullName));

            Assert.Contains("failed safe cleanup", exception.Message, StringComparison.Ordinal);
            Assert.True(Directory.Exists(staleRoot));
            Assert.Equal("drift", File.ReadAllText(config));
        }
        finally
        {
            File.WriteAllBytes(config, []);
            DeleteSyntheticPolicyRoot(staleRoot);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void MalformedPolicyRootSibling_IsPreservedAndFailsClosed()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var liveRoot = Directory.GetParent(RequiredValue(environment, "HOME"))!.FullName;
        var policyParent = Directory.GetParent(liveRoot)!.FullName;
        var malformedRoot = Path.Combine(policyParent, $"malformed-{Guid.NewGuid():N}");
        CopyPrivateDirectory(liveRoot, malformedRoot);
        try
        {
            var exception = Assert.Throws<UnauthorizedAccessException>(() =>
                GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent));

            Assert.Contains("unexpected entry", exception.Message, StringComparison.Ordinal);
            Assert.True(Directory.Exists(malformedRoot));
        }
        finally
        {
            DeleteSyntheticPolicyRoot(malformedRoot);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void WindowsAclDriftedStalePolicyRoot_IsPreservedAndFailsClosed()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoot = CreateSyntheticStalePolicyRoot(environment, complete: false, includeHome: false);
        var rootInfo = new DirectoryInfo(staleRoot);
        var original = rootInfo.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
        try
        {
            var drifted = rootInfo.GetAccessControl(AccessControlSections.Access);
            drifted.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadData,
                AccessControlType.Allow));
            rootInfo.SetAccessControl(drifted);

            Assert.Throws<UnauthorizedAccessException>(() =>
                GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(
                    Directory.GetParent(staleRoot)!.FullName));
            Assert.True(Directory.Exists(staleRoot));
        }
        finally
        {
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
            rootInfo.SetAccessControl(restored);
            DeleteSyntheticPolicyRoot(staleRoot);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public void UnixModeDriftedStalePolicyRoot_IsPreservedAndFailsClosed()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoot = CreateSyntheticStalePolicyRoot(environment, complete: false, includeHome: false);
        var originalMode = File.GetUnixFileMode(staleRoot);
        try
        {
            File.SetUnixFileMode(staleRoot, originalMode | UnixFileMode.GroupRead);

            Assert.Throws<UnauthorizedAccessException>(() =>
                GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(
                    Directory.GetParent(staleRoot)!.FullName));
            Assert.True(Directory.Exists(staleRoot));
        }
        finally
        {
            File.SetUnixFileMode(staleRoot, originalMode);
            DeleteSyntheticPolicyRoot(staleRoot);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [UnixFact]
    public void ReparseStalePolicyRoot_IsPreservedAndFailsClosed()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var liveRoot = Directory.GetParent(RequiredValue(environment, "HOME"))!.FullName;
        var policyParent = Directory.GetParent(liveRoot)!.FullName;
        var staleRoot = Path.Combine(
            policyParent,
            $"{Environment.ProcessId}-{1L:x16}-{Guid.NewGuid():N}");
        Directory.CreateSymbolicLink(staleRoot, liveRoot);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() =>
                GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent));
            Assert.True(Directory.Exists(staleRoot));
        }
        finally
        {
            Directory.Delete(staleRoot);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void PolicyParentRootLimit_IsEnforcedBeforeCleanup()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoots = Enumerable.Range(0, 256)
            .Select(_ => CreateSyntheticStalePolicyRoot(environment, complete: false, includeHome: false))
            .ToArray();
        var policyParent = Directory.GetParent(staleRoots[0])!.FullName;
        try
        {
            var exception = Assert.Throws<UnauthorizedAccessException>(() =>
                GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent));

            Assert.Contains("root limit", exception.Message, StringComparison.Ordinal);
            Assert.All(staleRoots, root => Assert.True(Directory.Exists(root)));
        }
        finally
        {
            foreach (var staleRoot in staleRoots)
                DeleteSyntheticPolicyRoot(staleRoot);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void CanonicallyNamedStalePolicyFile_IsPreservedAndFailsClosed()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var liveRoot = Directory.GetParent(RequiredValue(environment, "HOME"))!.FullName;
        var policyParent = Directory.GetParent(liveRoot)!.FullName;
        var stalePath = Path.Combine(
            policyParent,
            $"{Environment.ProcessId}-{1L:x16}-{Guid.NewGuid():N}");
        CopyPrivateFile(RequiredValue(environment, "GIT_CONFIG_GLOBAL"), stalePath);
        try
        {
            var exception = Assert.Throws<UnauthorizedAccessException>(() =>
                GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(policyParent));

            Assert.Contains("regular directory", exception.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(stalePath));
        }
        finally
        {
            if (File.Exists(stalePath)) File.Delete(stalePath);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void DriftedStalePolicyRoot_IsPreservedAndFailsClosed()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var staleRoot = CreateSyntheticStalePolicyRoot(environment, complete: true);
        var unexpected = Path.Combine(staleRoot, "unexpected");
        File.WriteAllText(unexpected, "drift");
        try
        {
            var exception = Assert.Throws<UnauthorizedAccessException>(() =>
                GitCommandEnvironmentPolicy.ReapStalePolicyRootsForTesting(
                    Directory.GetParent(staleRoot)!.FullName));

            Assert.Contains("failed safe cleanup", exception.Message, StringComparison.Ordinal);
            Assert.True(Directory.Exists(staleRoot));
            Assert.True(File.Exists(unexpected));
        }
        finally
        {
            File.Delete(unexpected);
            DeleteSyntheticPolicyRoot(staleRoot);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void UnexpectedIndexArtifact_IsRejected()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var indexes = Path.GetDirectoryName(GitCommandEnvironmentPolicy.CreateTemporaryIndexPath())!;
        var unexpected = Path.Combine(indexes, "unexpected.tmp");
        File.WriteAllBytes(unexpected, [1]);
        try
        {
            Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            File.Delete(unexpected);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void TemporaryIndexDirectory_IsRejected()
    {
        var indexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        var environment = CreateCommitEnvironment(indexPath);
        Directory.CreateDirectory(indexPath);
        try
        {
            Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            Directory.Delete(indexPath);
        }
    }

    [Fact]
    public void TemporaryIndexOutsidePrivatePolicyRoot_IsRejected()
    {
        var environment = new Dictionary<string, string?>(
            CreateCommitEnvironment(GitCommandEnvironmentPolicy.CreateTemporaryIndexPath()),
            StringComparer.Ordinal)
        {
            ["GIT_INDEX_FILE"] = Path.Combine(Path.GetTempPath(), "outside.index")
        };

        Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [Fact]
    public void UnexpectedPolicyRootEntry_IsRejected()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var root = Directory.GetParent(RequiredValue(environment, "HOME"))!.FullName;
        var unexpected = Path.Combine(root, "unexpected");
        File.WriteAllText(unexpected, "drift");
        try
        {
            Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            File.Delete(unexpected);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public void UnixDirectoryModeDrift_IsRejected()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var home = RequiredValue(environment, "HOME");
        var original = File.GetUnixFileMode(home);
        try
        {
            File.SetUnixFileMode(home, original | UnixFileMode.GroupRead);

            Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            File.SetUnixFileMode(home, original);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public void UnixFileModeDrift_IsRejected()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var config = RequiredValue(environment, "GIT_CONFIG_GLOBAL");
        var original = File.GetUnixFileMode(config);
        try
        {
            File.SetUnixFileMode(config, original | UnixFileMode.GroupRead);

            Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            File.SetUnixFileMode(config, original);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void WindowsDirectoryAclDrift_IsRejected()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var root = new DirectoryInfo(Directory.GetParent(RequiredValue(environment, "HOME"))!.FullName);
        var original = root.GetAccessControl(AccessControlSections.Access);
        var originalDescriptor = original.GetSecurityDescriptorBinaryForm();
        try
        {
            var drifted = root.GetAccessControl(AccessControlSections.Access);
            drifted.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            root.SetAccessControl(drifted);

            Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorBinaryForm(originalDescriptor, AccessControlSections.Access);
            root.SetAccessControl(restored);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void WindowsFileAclDrift_IsRejected()
    {
        var environment = GitCommandEnvironmentPolicy.CreateEnvironment();
        var config = new FileInfo(RequiredValue(environment, "GIT_CONFIG_GLOBAL"));
        var original = config.GetAccessControl(AccessControlSections.Access);
        var originalDescriptor = original.GetSecurityDescriptorBinaryForm();
        try
        {
            var drifted = config.GetAccessControl(AccessControlSections.Access);
            drifted.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadData,
                AccessControlType.Allow));
            config.SetAccessControl(drifted);

            Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            var restored = new FileSecurity();
            restored.SetSecurityDescriptorBinaryForm(originalDescriptor, AccessControlSections.Access);
            config.SetAccessControl(restored);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void WindowsSelectedIndexAclDrift_IsRejected()
    {
        var indexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        File.WriteAllBytes(indexPath, [1, 2, 3]);
        var environment = CreateCommitEnvironment(indexPath);
        var index = new FileInfo(indexPath);
        var original = index.GetAccessControl(AccessControlSections.Access);
        var originalDescriptor = original.GetSecurityDescriptorBinaryForm();
        try
        {
            var drifted = index.GetAccessControl(AccessControlSections.Access);
            drifted.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadData,
                AccessControlType.Allow));
            index.SetAccessControl(drifted);

            Assert.False(GitCommandEnvironmentPolicy.IsAuthorized(environment));
        }
        finally
        {
            var restored = new FileSecurity();
            restored.SetSecurityDescriptorBinaryForm(originalDescriptor, AccessControlSections.Access);
            index.SetAccessControl(restored);
            File.Delete(indexPath);
        }

        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(environment));
    }

    private static string CreateSyntheticStalePolicyRoot(
        IReadOnlyDictionary<string, string?> environment,
        bool complete,
        bool includeHome = true)
    {
        var liveHome = RequiredValue(environment, "HOME");
        var liveRoot = Directory.GetParent(liveHome)!.FullName;
        var policyParent = Directory.GetParent(liveRoot)!.FullName;
        var staleRoot = Path.Combine(
            policyParent,
            $"{Environment.ProcessId}-{1L:x16}-{Guid.NewGuid():N}");
        CopyPrivateDirectory(liveRoot, staleRoot);
        if (!includeHome)
            return staleRoot;
        CopyPrivateDirectory(liveHome, Path.Combine(staleRoot, "home"));
        if (!complete)
            return staleRoot;

        CopyPrivateDirectory(
            RequiredValue(environment, "GIT_CONFIG_VALUE_0"),
            Path.Combine(staleRoot, "empty-hooks"));
        var liveIndexPath = GitCommandEnvironmentPolicy.CreateTemporaryIndexPath();
        CopyPrivateDirectory(
            Path.GetDirectoryName(liveIndexPath)!,
            Path.Combine(staleRoot, "indexes"));
        CopyPrivateFile(
            RequiredValue(environment, "GIT_CONFIG_GLOBAL"),
            Path.Combine(staleRoot, "empty-gitconfig"));
        CopyPrivateFile(
            RequiredValue(environment, "GIT_CONFIG_VALUE_3"),
            Path.Combine(staleRoot, "empty-gitattributes"));
        return staleRoot;
    }

    private static void CopyPrivateDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        if (OperatingSystem.IsWindows())
        {
            var sourceSecurity = new DirectoryInfo(source)
                .GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var targetSecurity = new DirectorySecurity();
            CopyPrivateWindowsSecurity(sourceSecurity, targetSecurity);
            new DirectoryInfo(target).SetAccessControl(targetSecurity);
        }
        else
        {
            File.SetUnixFileMode(target, File.GetUnixFileMode(source));
        }
    }

    private static void CopyPrivateFile(string source, string target)
    {
        File.WriteAllBytes(target, []);
        if (OperatingSystem.IsWindows())
        {
            var sourceSecurity = new FileInfo(source)
                .GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var targetSecurity = new FileSecurity();
            CopyPrivateWindowsSecurity(sourceSecurity, targetSecurity);
            new FileInfo(target).SetAccessControl(targetSecurity);
        }
        else
        {
            File.SetUnixFileMode(target, File.GetUnixFileMode(source));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CopyPrivateWindowsSecurity(
        FileSystemSecurity source,
        FileSystemSecurity target)
    {
        var owner = source.GetOwner(typeof(SecurityIdentifier)) ??
            throw new InvalidOperationException("The source test security descriptor has no owner.");
        target.SetOwner(owner);
        target.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in source.GetAccessRules(
                     includeExplicit: true,
                     includeInherited: false,
                     typeof(SecurityIdentifier)))
        {
            target.AddAccessRule(rule);
        }
    }

    private static void DeleteSyntheticPolicyRoot(string root)
    {
        if (!Directory.Exists(root))
            return;

        var indexes = Path.Combine(root, "indexes");
        if (Directory.Exists(indexes))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(indexes))
                File.Delete(path);
        }
        foreach (var file in new[] { "empty-gitconfig", "empty-gitattributes" })
        {
            var path = Path.Combine(root, file);
            if (File.Exists(path)) File.Delete(path);
        }
        foreach (var directory in new[] { "home", "empty-hooks", "indexes" })
        {
            var path = Path.Combine(root, directory);
            if (Directory.Exists(path)) Directory.Delete(path);
        }
        if (Directory.Exists(root)) Directory.Delete(root);
    }

    private static IReadOnlyDictionary<string, string?> CreateCommitEnvironment(string? indexPath = null)
    {
        var overrides = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["GIT_AUTHOR_NAME"] = "Coding Agent",
            ["GIT_AUTHOR_EMAIL"] = "coding-agent@localhost.invalid",
            ["GIT_COMMITTER_NAME"] = "Coding Agent",
            ["GIT_COMMITTER_EMAIL"] = "coding-agent@localhost.invalid"
        };
        if (indexPath is not null)
            overrides["GIT_INDEX_FILE"] = indexPath;
        return GitCommandEnvironmentPolicy.CreateEnvironment(overrides);
    }

    private static string RequiredValue(IReadOnlyDictionary<string, string?> environment, string name) =>
        environment[name] ?? throw new InvalidOperationException($"Missing required test environment value: {name}.");
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Requires Unix file-mode semantics.";
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Requires Windows ACL semantics.";
    }
}
