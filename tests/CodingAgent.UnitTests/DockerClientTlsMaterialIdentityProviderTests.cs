using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DockerClientTlsMaterialIdentityProviderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2030, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "CodingAgent",
        "docker-tls-provider-tests",
        Guid.NewGuid().ToString("N"));

    public DockerClientTlsMaterialIdentityProviderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ResolveSnapshotAndVerify_UsesPrivateReadOnlyCopyAndDisposeRemovesIt()
    {
        var material = CreateMaterial();
        var provider = CreateProvider(material.Options);

        var snapshot = provider.ResolveSnapshotAndVerify();
        var snapshotDirectory = Path.GetDirectoryName(snapshot.CaCertificatePath)!;
        var snapshotRoot = Path.GetDirectoryName(snapshotDirectory)!;
        var ownerPath = Path.Combine(snapshotDirectory, DockerClientTlsMaterialIdentityProvider.SnapshotOwnerFileName);
        var rootCustodyPath = Path.Combine(
            snapshotRoot,
            DockerClientTlsMaterialIdentityProvider.SnapshotRootCoordinationFileName);

        Assert.True(DockerClientTlsMaterialIdentityProvider.TryParseSnapshotDirectoryName(
            Path.GetFileName(snapshotDirectory),
            out var ownerProcessId,
            out _,
            out _));
        Assert.Equal(Environment.ProcessId, ownerProcessId);
        Assert.Equal(
            new[] { "ca.pem", "cert.pem", "key.pem", DockerClientTlsMaterialIdentityProvider.SnapshotOwnerFileName },
            Directory.EnumerateFiles(snapshotDirectory).Select(Path.GetFileName).Order().ToArray());
        Assert.Throws<IOException>(() => new FileStream(
            ownerPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.None));
        Assert.NotEqual(material.Options.DockerTlsCaCertificatePath, snapshot.CaCertificatePath);
        Assert.NotEqual(material.Options.DockerTlsClientCertificatePath, snapshot.ClientCertificatePath);
        Assert.NotEqual(material.Options.DockerTlsClientKeyPath, snapshot.ClientKeyPath);
        Assert.Equal(File.ReadAllText(material.Options.DockerTlsCaCertificatePath), File.ReadAllText(snapshot.CaCertificatePath));
        Assert.Equal(File.ReadAllText(material.Options.DockerTlsClientCertificatePath), File.ReadAllText(snapshot.ClientCertificatePath));
        Assert.Equal(File.ReadAllText(material.Options.DockerTlsClientKeyPath), File.ReadAllText(snapshot.ClientKeyPath));
        Assert.Equal(1, snapshot.Identity.CaCertificateCount);
        Assert.Equal(1, snapshot.Identity.ClientCertificateCount);
        Assert.All(
            new[]
            {
                snapshot.Identity.CaCertificateBundleSha256,
                snapshot.Identity.ClientCertificateBundleSha256,
                snapshot.Identity.ClientLeafCertificateSha256,
                snapshot.Identity.ClientPublicKeySpkiSha256
            },
            value => Assert.Matches("^[0-9a-f]{64}$", value));
        if (OperatingSystem.IsWindows())
        {
            AssertPrivateWindowsDirectory(snapshotRoot);
            AssertPrivateWindowsDirectory(snapshotDirectory);
            AssertPrivateWindowsWritableFile(rootCustodyPath);
            AssertPrivateWindowsFile(ownerPath);
            AssertPrivateWindowsFile(snapshot.CaCertificatePath);
            AssertPrivateWindowsFile(snapshot.ClientCertificatePath);
            AssertPrivateWindowsFile(snapshot.ClientKeyPath);
        }
        else
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(snapshotDirectory));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(rootCustodyPath));
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(ownerPath));
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(snapshot.CaCertificatePath));
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(snapshot.ClientCertificatePath));
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(snapshot.ClientKeyPath));
        }

        provider.Dispose();

        Assert.False(Directory.Exists(snapshotDirectory));
        Assert.Throws<ObjectDisposedException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveSnapshotAndVerify_RejectsWindowsSnapshotAclDrift()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var material = CreateMaterial();
        using var provider = CreateProvider(material.Options);
        var snapshot = provider.ResolveSnapshotAndVerify();
        var file = new FileInfo(snapshot.ClientKeyPath);
        var original = file.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var drifted = file.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        drifted.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read,
            AccessControlType.Allow));
        file.SetAccessControl(drifted);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        }
        finally
        {
            file.SetAccessControl(original);
        }
    }

    [Fact]
    public void ResolveSnapshotAndVerify_RejectsWindowsSnapshotDirectoryAclDrift()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var material = CreateMaterial();
        using var provider = CreateProvider(material.Options);
        var snapshot = provider.ResolveSnapshotAndVerify();
        var snapshotDirectory = Path.GetDirectoryName(snapshot.ClientKeyPath)!;

        AssertWindowsDirectoryAclDriftRejected(provider, snapshotDirectory);
    }

    [Fact]
    public void ResolveSnapshotAndVerify_RejectsWindowsSnapshotRootAclDrift()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var material = CreateMaterial();
        using var provider = CreateProvider(material.Options);
        var snapshot = provider.ResolveSnapshotAndVerify();
        var snapshotDirectory = Path.GetDirectoryName(snapshot.ClientKeyPath)!;
        var snapshotRoot = Path.GetDirectoryName(snapshotDirectory)!;

        AssertWindowsDirectoryAclDriftRejected(provider, snapshotRoot);
    }

    [Fact]
    public void ResolveSnapshotAndVerify_RejectsSnapshotContentDriftAfterPermissionsAreRestored()
    {
        var material = CreateMaterial();
        using var provider = CreateProvider(material.Options);
        var snapshot = provider.ResolveSnapshotAndVerify();

        if (OperatingSystem.IsWindows())
        {
            var originalContents = File.ReadAllText(snapshot.ClientKeyPath);
            File.Delete(snapshot.ClientKeyPath);
            File.WriteAllText(snapshot.ClientKeyPath, originalContents + "\ntamper");
            new FileInfo(snapshot.ClientKeyPath)
                .SetAccessControl(CreatePrivateWindowsReadOnlyFileSecurity());
        }
        else
        {
            File.SetUnixFileMode(
                snapshot.ClientKeyPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.AppendAllText(snapshot.ClientKeyPath, "\ntamper");
            File.SetUnixFileMode(snapshot.ClientKeyPath, UnixFileMode.UserRead);
        }

        Assert.Throws<InvalidOperationException>(() => provider.ResolveSnapshotAndVerify());
    }

    [Fact]
    public void ResolveSnapshotAndVerify_RejectsUnexpectedSnapshotEntry()
    {
        var material = CreateMaterial();
        using var provider = CreateProvider(material.Options);
        var snapshot = provider.ResolveSnapshotAndVerify();
        var unexpected = Path.Combine(Path.GetDirectoryName(snapshot.ClientKeyPath)!, "unexpected.txt");
        File.WriteAllText(unexpected, "unexpected");
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        }
        finally
        {
            File.Delete(unexpected);
        }
    }

    [Fact]
    public void SnapshotReaper_PreservesLockedResidueAndDeletesItAfterLeaseRelease()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue(holdOwnerLease: true);
        try
        {
            using var firstProvider = CreateProvider(material.Options);
            _ = firstProvider.ResolveSnapshotAndVerify();
            Assert.True(Directory.Exists(residue.DirectoryPath));
        }
        finally
        {
            residue.OwnerLease?.Dispose();
        }

        using var secondProvider = CreateProvider(material.Options);
        _ = secondProvider.ResolveSnapshotAndVerify();

        Assert.False(Directory.Exists(residue.DirectoryPath));
    }

    [Fact]
    public void SnapshotReaper_DeletesPidReuseAndPartialCreationResidue()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        using var current = Process.GetCurrentProcess();
        var currentStartTicks = current.StartTime.ToUniversalTime().Ticks;
        var reusedPidResidue = CreateStaleSnapshotResidue(
            processId: Environment.ProcessId,
            processStartUtcTicks: currentStartTicks - 1);
        var partialResidue = CreateStaleSnapshotResidue(
            includeOwner: false,
            complete: false);

        using var provider = CreateProvider(material.Options);
        _ = provider.ResolveSnapshotAndVerify();

        Assert.False(Directory.Exists(reusedPidResidue.DirectoryPath));
        Assert.False(Directory.Exists(partialResidue.DirectoryPath));
    }

    [Fact]
    public void SnapshotReaper_PreservesLiveProcessIncarnationWithoutDependingOnlyOnTheLock()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        using var current = Process.GetCurrentProcess();
        var residue = CreateStaleSnapshotResidue(
            processId: Environment.ProcessId,
            processStartUtcTicks: current.StartTime.ToUniversalTime().Ticks,
            processSessionId: GetProcessSessionId(current));

        using (var provider = CreateProvider(material.Options))
        {
            _ = provider.ResolveSnapshotAndVerify();
            Assert.True(Directory.Exists(residue.DirectoryPath));
        }

        DeleteTestSnapshotDirectory(residue.DirectoryPath);
    }

    [Fact]
    public void SnapshotReaper_RejectsMalformedOwnerMetadataAndPreservesResidue()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue(ownerContents: "malformed\n");
        using var provider = CreateProvider(material.Options);

        Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        Assert.True(Directory.Exists(residue.DirectoryPath));
    }

    [Fact]
    public void SnapshotReaper_RejectsPermissionDriftAndPreservesResidue()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue();
        var ownerPath = Path.Combine(
            residue.DirectoryPath,
            DockerClientTlsMaterialIdentityProvider.SnapshotOwnerFileName);
        if (OperatingSystem.IsWindows())
        {
            var file = new FileInfo(ownerPath);
            var drifted = file.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            drifted.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.Read,
                AccessControlType.Allow));
            file.SetAccessControl(drifted);
        }
        else
        {
            File.SetUnixFileMode(
                ownerPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }
        using var provider = CreateProvider(material.Options);

        Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        Assert.True(Directory.Exists(residue.DirectoryPath));
    }

    [Fact]
    public void SnapshotReaper_RejectsRootCustodyPermissionDrift()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var custodyPath = Path.Combine(
            SnapshotRoot,
            DockerClientTlsMaterialIdentityProvider.SnapshotRootCoordinationFileName);
        if (OperatingSystem.IsWindows())
        {
            var file = new FileInfo(custodyPath);
            var drifted = file.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            drifted.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.Read,
                AccessControlType.Allow));
            file.SetAccessControl(drifted);
        }
        else
        {
            File.SetUnixFileMode(
                custodyPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }
        using var provider = CreateProvider(material.Options);

        Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        Assert.True(File.Exists(custodyPath));
    }

    [Fact]
    public void SnapshotReaper_PreservesTooYoungResidue()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue();
        Directory.SetLastWriteTimeUtc(residue.DirectoryPath, Now.AddMinutes(-1).UtcDateTime);

        using (var provider = CreateProvider(material.Options))
        {
            _ = provider.ResolveSnapshotAndVerify();
            Assert.True(Directory.Exists(residue.DirectoryPath));
        }

        DeleteTestSnapshotDirectory(residue.DirectoryPath);
    }

    [Fact]
    public void SnapshotReaper_RejectsFutureTimestampAndPreservesResidue()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue();
        Directory.SetLastWriteTimeUtc(residue.DirectoryPath, Now.AddMinutes(1).UtcDateTime);
        using var provider = CreateProvider(material.Options);

        Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        Assert.True(Directory.Exists(residue.DirectoryPath));
    }

    [Fact]
    public void SnapshotReaper_RejectsOversizedOwnerResidueAndPreservesIt()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue(ownerContents: new string('x', 513));
        using var provider = CreateProvider(material.Options);

        Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        Assert.True(Directory.Exists(residue.DirectoryPath));
    }

    [Fact]
    public void SnapshotReaper_RejectsCreationAtBoundedDirectoryCapacity()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        for (var index = 0; index < DockerClientTlsMaterialIdentityProvider.MaximumSnapshotDirectories; index++)
        {
            var nonce = RandomNumberGenerator.GetHexString(64).ToLowerInvariant();
            var directoryName = DockerClientTlsMaterialIdentityProvider.CreateSnapshotDirectoryName(
                int.MaxValue,
                index + 1L,
                nonce);
            var directoryPath = Path.Combine(SnapshotRoot, directoryName);
            CreatePrivateTestDirectory(directoryPath);
            Directory.SetLastWriteTimeUtc(directoryPath, Now.AddMinutes(-1).UtcDateTime);
        }
        using var provider = CreateProvider(material.Options);

        Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        Assert.Equal(
            DockerClientTlsMaterialIdentityProvider.MaximumSnapshotDirectories,
            Directory.EnumerateDirectories(SnapshotRoot).Count());
    }

    [Fact]
    public void SnapshotReaper_RejectsUnexpectedEntryAndPreservesResidue()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue();
        File.WriteAllText(Path.Combine(residue.DirectoryPath, "unexpected.txt"), "unexpected");
        Directory.SetLastWriteTimeUtc(residue.DirectoryPath, Now.AddHours(-1).UtcDateTime);
        using var provider = CreateProvider(material.Options);

        Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        Assert.True(Directory.Exists(residue.DirectoryPath));
    }

    [Fact]
    public void SnapshotReaper_SerializesConcurrentReapers()
    {
        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue();

        Parallel.Invoke(
            () =>
            {
                using var provider = CreateProvider(material.Options);
                _ = provider.ResolveSnapshotAndVerify();
            },
            () =>
            {
                using var provider = CreateProvider(material.Options);
                _ = provider.ResolveSnapshotAndVerify();
            });

        Assert.False(Directory.Exists(residue.DirectoryPath));
    }

    [Fact]
    public void DisposeAndFirstResolve_AreSerializedWithoutLeavingSnapshotResidue()
    {
        var material = CreateMaterial();
        for (var iteration = 0; iteration < 8; iteration++)
        {
            var provider = CreateProvider(material.Options);
            Parallel.Invoke(
                () =>
                {
                    try
                    {
                        _ = provider.ResolveSnapshotAndVerify();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Dispose won the race before lazy snapshot initialization began.
                    }
                },
                provider.Dispose);
            provider.Dispose();
        }

        if (Directory.Exists(SnapshotRoot))
            Assert.Empty(Directory.EnumerateDirectories(SnapshotRoot));
    }

    [Fact]
    public async Task SnapshotReaper_WindowsKilledChildReleasesExclusiveCustodyForCleanup()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var material = CreateMaterial();
        InitializeSnapshotRoot(material.Options);
        var residue = CreateStaleSnapshotResidue();
        var ownerPath = Path.Combine(
            residue.DirectoryPath,
            DockerClientTlsMaterialIdentityProvider.SnapshotOwnerFileName);
        var command = """
            $path=[System.IO.Path]::GetFullPath($env:CODING_AGENT_TEST_LEASE_PATH)
            if($path.StartsWith('\\')){
                $ioPath='\\?\UNC\' + $path.Substring(2)
            }else{
                $ioPath='\\?\' + $path
            }
            $stream=[System.IO.File]::Open(
                $ioPath,
                [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::Read,
                [System.IO.FileShare]::None)
            try{
                [Console]::Out.WriteLine('READY')
                [Console]::Out.WriteLine(('PID=' + $PID))
                [Console]::Out.WriteLine(('PATH=' + $path))
                [Console]::Out.Flush()
                while($true){
                    $message=[Console]::In.ReadLine()
                    if($null -eq $message){
                        [System.Threading.Thread]::Sleep([System.Threading.Timeout]::Infinite)
                    }
                    if($message -eq 'PING'){
                        $leaseHandle=$stream.SafeFileHandle
                        $addedRef=$false
                        $leaseHandle.DangerousAddRef([ref]$addedRef)
                        try{
                            [Console]::Out.WriteLine('LOCKED')
                            [Console]::Out.Flush()
                            $ack=[Console]::In.ReadLine()
                            if($ack -ne 'CHECKED'){
                                throw ('Unexpected lease-check acknowledgement: ' + $ack)
                            }
                        }finally{
                            if($addedRef){
                                $leaseHandle.DangerousRelease()
                            }
                        }
                    }
                }
            }finally{
                $stream.Dispose()
            }
            """;
        var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + encodedCommand,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.Environment["CODING_AGENT_TEST_LEASE_PATH"] = ownerPath;
        using var child = Process.Start(startInfo) ??
            throw new InvalidOperationException("Failed to start the Windows lease-holder child process.");
        try
        {
            var ready = await child.StandardOutput.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
            var childIdentity = await child.StandardOutput.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
            var childOwnerPath = await child.StandardOutput.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("READY", ready);
            Assert.Equal($"PID={child.Id}", childIdentity);
            Assert.True(
                string.Equals(
                    $"PATH={Path.GetFullPath(ownerPath)}",
                    childOwnerPath,
                    StringComparison.OrdinalIgnoreCase),
                $"Lease-holder child opened an unexpected owner path: {childOwnerPath}");
            await AssertWindowsLeaseHolderOwnsPathAsync(child, ownerPath);

            using (var activeProvider = CreateProvider(material.Options))
            {
                _ = activeProvider.ResolveSnapshotAndVerify();
                await AssertWindowsLeaseHolderOwnsPathAsync(child, ownerPath);
                Assert.True(Directory.Exists(residue.DirectoryPath));
            }

            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

            using var cleanupProvider = CreateProvider(material.Options);
            _ = cleanupProvider.ResolveSnapshotAndVerify();
            Assert.False(Directory.Exists(residue.DirectoryPath));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [Fact]
    public void SnapshotReaper_DoesNotAdoptLegacyV2Namespace()
    {
        var material = CreateMaterial();
        var legacyRoot = Path.Combine(_root, "docker-tls-snapshots-v2");
        var legacyDirectory = Path.Combine(
            legacyRoot,
            "tls-" + RandomNumberGenerator.GetHexString(64).ToLowerInvariant());
        Directory.CreateDirectory(legacyDirectory);
        File.WriteAllText(Path.Combine(legacyDirectory, "key.pem"), "legacy");

        using var provider = CreateProvider(material.Options);
        _ = provider.ResolveSnapshotAndVerify();

        Assert.True(Directory.Exists(legacyDirectory));
    }

    [Fact]
    public void ResolveAndVerify_CaBundleIdentityUsesTrustSetSemantics()
    {
        using var firstCa = CreateCa("CN=Root A");
        using var secondCa = CreateCa("CN=Root B");
        using var client = CreateClient(firstCa, "CN=client");
        var first = CreateMaterial(
            caPem: JoinPem(CertificatePem(firstCa), CertificatePem(secondCa)),
            clientPem: CertificatePem(client),
            keyPem: PrivateKeyPem(client));
        var second = CreateMaterial(
            caPem: JoinPem(CertificatePem(secondCa), CertificatePem(firstCa)),
            clientPem: CertificatePem(client),
            keyPem: PrivateKeyPem(client));
        using var firstProvider = CreateProvider(first.Options);
        using var secondProvider = CreateProvider(second.Options);

        var firstIdentity = firstProvider.ResolveAndVerify();
        var secondIdentity = secondProvider.ResolveAndVerify();

        Assert.Equal(2, firstIdentity.CaCertificateCount);
        Assert.Equal(firstIdentity.CaCertificateBundleSha256, secondIdentity.CaCertificateBundleSha256);
        Assert.Equal(firstIdentity, secondIdentity);
    }

    [Fact]
    public void ResolveAndVerify_ValidIntermediateChainBuildsOnlyFromConfiguredSnapshot()
    {
        using var root = CreateCa("CN=Root");
        using var intermediate = CreateCa("CN=Intermediate", root);
        using var client = CreateClient(intermediate, "CN=client");
        var material = CreateMaterial(
            CertificatePem(root),
            JoinPem(CertificatePem(client), CertificatePem(intermediate)),
            PrivateKeyPem(client));
        using var provider = CreateProvider(material.Options);

        var identity = provider.ResolveAndVerify();

        Assert.Equal(1, identity.CaCertificateCount);
        Assert.Equal(2, identity.ClientCertificateCount);
    }

    [Fact]
    public void ResolveAndVerify_UntrustedClientIssuerFailsClosed()
    {
        using var trustedRoot = CreateCa("CN=TrustedRoot");
        using var untrustedRoot = CreateCa("CN=UntrustedRoot");
        using var client = CreateClient(untrustedRoot, "CN=client");
        var material = CreateMaterial(
            CertificatePem(trustedRoot),
            CertificatePem(client),
            PrivateKeyPem(client));
        using var provider = CreateProvider(material.Options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveAndVerify_SameSubjectWrongIntermediateSignatureFailsClosed()
    {
        using var root = CreateCa("CN=Root");
        using var signingIntermediate = CreateCa(
            "CN=CodingAgentSharedIntermediate",
            root,
            uniqueSubject: false);
        using var wrongIntermediate = CreateCa(
            "CN=CodingAgentSharedIntermediate",
            root,
            uniqueSubject: false);
        using var client = CreateClient(signingIntermediate, "CN=client");
        var material = CreateMaterial(
            CertificatePem(root),
            JoinPem(CertificatePem(client), CertificatePem(wrongIntermediate)),
            PrivateKeyPem(client));
        using var provider = CreateProvider(material.Options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveAndVerify_MissingIntermediateFailsClosed()
    {
        using var root = CreateCa("CN=Root");
        using var intermediate = CreateCa("CN=Intermediate", root);
        using var client = CreateClient(intermediate, "CN=client");
        var material = CreateMaterial(
            CertificatePem(root),
            CertificatePem(client),
            PrivateKeyPem(client));
        using var provider = CreateProvider(material.Options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveAndVerify_ExtraneousClientChainCertificateFailsClosed()
    {
        using var root = CreateCa("CN=Root");
        using var unrelatedCa = CreateCa("CN=Unrelated");
        using var client = CreateClient(root, "CN=client");
        var material = CreateMaterial(
            CertificatePem(root),
            JoinPem(CertificatePem(client), CertificatePem(unrelatedCa)),
            PrivateKeyPem(client));
        using var provider = CreateProvider(material.Options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveSnapshotAndVerify_SourceRotationAfterAdmissionFailsButSnapshotRemainsFrozen()
    {
        var material = CreateMaterial();
        using var provider = CreateProvider(material.Options);
        var snapshot = provider.ResolveSnapshotAndVerify();
        var frozenCa = File.ReadAllText(snapshot.CaCertificatePath);
        using var replacementCa = CreateCa("CN=Replacement Root");

        WriteText(material.Options.DockerTlsCaCertificatePath, CertificatePem(replacementCa), privateKey: false);

        var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveSnapshotAndVerify());
        Assert.StartsWith("Docker ", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(frozenCa, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(frozenCa, File.ReadAllText(snapshot.CaCertificatePath));
    }

    [Fact]
    public void ResolveAndVerify_RejectsMismatchedPrivateKey()
    {
        using var ca = CreateCa("CN=Root");
        using var client = CreateClient(ca, "CN=client");
        using var otherClient = CreateClient(ca, "CN=other-client");
        var material = CreateMaterial(
            CertificatePem(ca),
            CertificatePem(client),
            PrivateKeyPem(otherClient));
        using var provider = CreateProvider(material.Options);

        var error = Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());

        Assert.DoesNotContain(PrivateKeyPem(otherClient), error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("not-yet-valid")]
    [InlineData("server-only")]
    [InlineData("dual-use")]
    [InlineData("ca-leaf")]
    [InlineData("no-digital-signature")]
    [InlineData("rsa-1024")]
    public void ResolveAndVerify_RejectsUnsafeClientCertificateProfiles(string mutation)
    {
        using var ca = CreateCa("CN=Root");
        var notBefore = Now.AddDays(-1);
        var notAfter = Now.AddDays(1);
        string[] eku = [DockerClientTlsMaterialIdentityProvider.ClientAuthenticationOid];
        X509KeyUsageFlags? keyUsage = X509KeyUsageFlags.DigitalSignature;
        var isCa = false;
        var keySize = 2048;
        switch (mutation)
        {
            case "expired":
                notBefore = Now.AddDays(-3);
                notAfter = Now.AddDays(-1);
                break;
            case "not-yet-valid":
                notBefore = Now.AddDays(1);
                notAfter = Now.AddDays(2);
                break;
            case "server-only":
                eku = [DockerClientTlsMaterialIdentityProvider.ServerAuthenticationOid];
                break;
            case "dual-use":
                eku =
                [
                    DockerClientTlsMaterialIdentityProvider.ClientAuthenticationOid,
                    DockerClientTlsMaterialIdentityProvider.ServerAuthenticationOid
                ];
                break;
            case "ca-leaf":
                isCa = true;
                keyUsage = X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign;
                break;
            case "no-digital-signature":
                keyUsage = X509KeyUsageFlags.KeyEncipherment;
                break;
            case "rsa-1024":
                keySize = 1024;
                break;
        }
        using var client = CreateClient(
            ca,
            "CN=client",
            notBefore,
            notAfter,
            keyUsage,
            eku,
            isCa,
            keySize);
        var material = CreateMaterial(
            CertificatePem(ca),
            CertificatePem(client),
            PrivateKeyPem(client));
        using var provider = CreateProvider(material.Options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveAndVerify_AllowsClientCertificateWithoutKeyUsageExtension()
    {
        using var ca = CreateCa("CN=Root");
        using var client = CreateClient(
            ca,
            "CN=client",
            keyUsage: null,
            enhancedKeyUsages: [DockerClientTlsMaterialIdentityProvider.ClientAuthenticationOid]);
        var material = CreateMaterial(
            CertificatePem(ca),
            CertificatePem(client),
            PrivateKeyPem(client));
        using var provider = CreateProvider(material.Options);

        var identity = provider.ResolveAndVerify();

        Assert.Equal(1, identity.ClientCertificateCount);
    }

    [Theory]
    [InlineData("duplicate-ca")]
    [InlineData("extra-certificate-block")]
    [InlineData("encrypted-key")]
    [InlineData("multiple-keys")]
    public void ResolveAndVerify_RejectsAmbiguousOrUnsupportedPem(string mutation)
    {
        using var ca = CreateCa("CN=Root");
        using var client = CreateClient(ca, "CN=client");
        var caPem = CertificatePem(ca);
        var clientPem = CertificatePem(client);
        var keyPem = PrivateKeyPem(client);
        switch (mutation)
        {
            case "duplicate-ca":
                caPem = JoinPem(caPem, caPem);
                break;
            case "extra-certificate-block":
                clientPem = JoinPem(clientPem, PublicKeyPem(client));
                break;
            case "encrypted-key":
                keyPem = EncryptedPrivateKeyPem(client);
                break;
            case "multiple-keys":
                keyPem = JoinPem(keyPem, keyPem);
                break;
        }
        var material = CreateMaterial(caPem, clientPem, keyPem);
        using var provider = CreateProvider(material.Options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveAndVerify_RejectsOversizedMaterialBeforePemParsing()
    {
        var material = CreateMaterial();
        File.WriteAllText(
            material.Options.DockerTlsCaCertificatePath,
            new string(' ', DockerClientTlsMaterialIdentityProvider.MaximumCertificateFileBytes + 1),
            new UTF8Encoding(false));
        using var provider = CreateProvider(material.Options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveAndVerify_RejectsNulAndInvalidUtf8()
    {
        var nulMaterial = CreateMaterial();
        File.WriteAllBytes(
            nulMaterial.Options.DockerTlsCaCertificatePath,
            Encoding.UTF8.GetBytes("-----BEGIN CERTIFICATE-----\0-----END CERTIFICATE-----\n"));
        using var nulProvider = CreateProvider(nulMaterial.Options);
        Assert.Throws<InvalidOperationException>(() => nulProvider.ResolveAndVerify());

        var invalidUtf8Material = CreateMaterial();
        File.WriteAllBytes(invalidUtf8Material.Options.DockerTlsCaCertificatePath, [0xc3, 0x28]);
        using var invalidUtf8Provider = CreateProvider(invalidUtf8Material.Options);
        Assert.Throws<InvalidOperationException>(() => invalidUtf8Provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveAndVerify_RejectsLinkedMaterialFileWhenSupported()
    {
        var material = CreateMaterial();
        var linkPath = Path.Combine(Path.GetDirectoryName(material.Options.DockerTlsCaCertificatePath)!, "ca-link.pem");
        try
        {
            File.CreateSymbolicLink(linkPath, material.Options.DockerTlsCaCertificatePath);
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }
        var options = CopyOptions(material.Options, caPath: linkPath);
        using var provider = CreateProvider(options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    [Fact]
    public void ResolveAndVerify_RejectsBroadUnixPrivateKeyMode()
    {
        if (OperatingSystem.IsWindows())
            return;
        var material = CreateMaterial();
        File.SetUnixFileMode(
            material.Options.DockerTlsClientKeyPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        using var provider = CreateProvider(material.Options);

        Assert.Throws<InvalidOperationException>(() => provider.ResolveAndVerify());
    }

    private void InitializeSnapshotRoot(AgentExecutionOptions options)
    {
        using var provider = CreateProvider(options);
        _ = provider.ResolveSnapshotAndVerify();
    }

    private StaleSnapshotResidue CreateStaleSnapshotResidue(
        int processId = int.MaxValue,
        long processStartUtcTicks = 1,
        int processSessionId = -1,
        bool includeOwner = true,
        bool complete = true,
        bool holdOwnerLease = false,
        string? ownerContents = null)
    {
        var nonce = RandomNumberGenerator.GetHexString(64).ToLowerInvariant();
        var directoryName = DockerClientTlsMaterialIdentityProvider.CreateSnapshotDirectoryName(
            processId,
            processStartUtcTicks,
            nonce);
        var directoryPath = Path.Combine(SnapshotRoot, directoryName);
        CreatePrivateTestDirectory(directoryPath);

        FileStream? ownerLease = null;
        if (includeOwner)
        {
            ownerContents ??= DockerClientTlsMaterialIdentityProvider.CreateSnapshotOwnerContent(
                processId,
                processStartUtcTicks,
                processSessionId,
                nonce,
                Now.AddHours(-1).UtcTicks);
            ownerLease = WritePrivateTestFile(
                Path.Combine(
                    directoryPath,
                    DockerClientTlsMaterialIdentityProvider.SnapshotOwnerFileName),
                ownerContents,
                holdOpen: holdOwnerLease);
        }
        if (complete)
        {
            _ = WritePrivateTestFile(Path.Combine(directoryPath, "ca.pem"), "ca\n", holdOpen: false);
            _ = WritePrivateTestFile(Path.Combine(directoryPath, "cert.pem"), "cert\n", holdOpen: false);
            _ = WritePrivateTestFile(Path.Combine(directoryPath, "key.pem"), "key\n", holdOpen: false);
        }
        else
        {
            _ = WritePrivateTestFile(Path.Combine(directoryPath, "key.pem"), "partial\n", holdOpen: false);
        }

        Directory.SetLastWriteTimeUtc(directoryPath, Now.AddHours(-1).UtcDateTime);
        return new StaleSnapshotResidue(directoryPath, ownerLease);
    }

    private static void CreatePrivateTestDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsWindows())
            new DirectoryInfo(path).SetAccessControl(CreatePrivateWindowsDirectorySecurity());
        else
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static FileStream? WritePrivateTestFile(string path, string contents, bool holdOpen)
    {
        var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            4096,
            FileOptions.WriteThrough);
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(contents);
            try
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }

            if (OperatingSystem.IsWindows())
                new FileInfo(path).SetAccessControl(CreatePrivateWindowsReadOnlyFileSecurity());
            else
                File.SetUnixFileMode(path, UnixFileMode.UserRead);
            if (holdOpen)
                return stream;
            stream.Dispose();
            return null;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task AssertWindowsLeaseHolderOwnsPathAsync(Process child, string ownerPath)
    {
        Assert.False(child.HasExited, "The Windows lease-holder child exited while custody was required.");
        await child.StandardInput.WriteLineAsync("PING");
        await child.StandardInput.FlushAsync();
        var response = await child.StandardOutput.ReadLineAsync()
            .WaitAsync(TimeSpan.FromSeconds(10));
        if (response is null)
        {
            var error = await child.StandardError.ReadToEndAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Fail($"The Windows lease-holder child exited before confirming custody: {error}");
        }
        Assert.Equal("LOCKED", response);

        try
        {
            var competingHandle = CreateFileW(
                ToExtendedLengthWindowsPath(ownerPath),
                GenericRead,
                FileShareModeNone,
                IntPtr.Zero,
                OpenExisting,
                FileAttributeNormal,
                IntPtr.Zero);
            var openError = Marshal.GetLastPInvokeError();
            using (competingHandle)
            {
                Assert.True(
                    competingHandle.IsInvalid,
                    $"The Windows lease-holder child did not retain exclusive custody of '{ownerPath}'.");
            }

            Assert.Equal(ErrorSharingViolation, openError);
        }
        finally
        {
            if (!child.HasExited)
            {
                await child.StandardInput.WriteLineAsync("CHECKED");
                await child.StandardInput.FlushAsync();
            }
        }
    }

    private static string ToExtendedLengthWindowsPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            return fullPath;
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + fullPath[2..];
        return @"\\?\" + fullPath;
    }

    private const uint GenericRead = 0x80000000;
    private const uint FileShareModeNone = 0;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;
    private const int ErrorSharingViolation = 32;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string path,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    private static int GetProcessSessionId(Process process)
    {
        try
        {
            return process.SessionId;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return -1;
        }
    }

    private static void DeleteTestSnapshotDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }

    private string SnapshotRoot => Path.Combine(_root, "snapshots");

    public void Dispose()
    {
        if (!Directory.Exists(_root))
            return;
        var fullRoot = Path.GetFullPath(_root);
        var expectedParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CodingAgent", "docker-tls-provider-tests"));
        if (!string.Equals(
                Path.GetDirectoryName(fullRoot),
                expectedParent,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Refusing to clean a TLS test directory outside the test root.");
        }
        Directory.Delete(fullRoot, recursive: true);
    }

    private Material CreateMaterial(
        string? caPem = null,
        string? clientPem = null,
        string? keyPem = null)
    {
        X509Certificate2? generatedCa = null;
        X509Certificate2? generatedClient = null;
        try
        {
            if (caPem is null || clientPem is null || keyPem is null)
            {
                generatedCa = CreateCa("CN=Root");
                generatedClient = CreateClient(generatedCa, "CN=client");
                caPem ??= CertificatePem(generatedCa);
                clientPem ??= CertificatePem(generatedClient);
                keyPem ??= PrivateKeyPem(generatedClient);
            }

            var directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var caPath = Path.Combine(directory, "ca.pem");
            var clientPath = Path.Combine(directory, "cert.pem");
            var keyPath = Path.Combine(directory, "key.pem");
            WriteText(caPath, caPem, privateKey: false);
            WriteText(clientPath, clientPem, privateKey: false);
            WriteText(keyPath, keyPem, privateKey: true);
            var options = new AgentExecutionOptions
            {
                Backend = "Docker",
                DockerExecutable = OperatingSystem.IsWindows()
                    ? @"C:\Program Files\Docker\docker.exe"
                    : "/usr/bin/docker",
                DockerHost = "tcp://docker.internal.test:2376",
                DockerTlsCaCertificatePath = caPath,
                DockerTlsClientCertificatePath = clientPath,
                DockerTlsClientKeyPath = keyPath,
                DockerCliConfigDirectory = Path.Combine(directory, "docker-cli-empty")
            };
            return new Material(options);
        }
        finally
        {
            generatedClient?.Dispose();
            generatedCa?.Dispose();
        }
    }

    [SupportedOSPlatform("windows")]
    private static void AssertWindowsDirectoryAclDriftRejected(
        DockerClientTlsMaterialIdentityProvider provider,
        string path)
    {
        var directory = new DirectoryInfo(path);
        var drifted = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        drifted.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        directory.SetAccessControl(drifted);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => provider.ResolveSnapshotAndVerify());
        }
        finally
        {
            directory.SetAccessControl(CreatePrivateWindowsDirectorySecurity());
        }
    }

    [SupportedOSPlatform("windows")]
    private static void AssertPrivateWindowsDirectory(string path) =>
        AssertPrivateWindowsSecurity(
            new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
            isDirectory: true,
            ownerReadOnly: false);

    [SupportedOSPlatform("windows")]
    private static void AssertPrivateWindowsFile(string path) =>
        AssertPrivateWindowsSecurity(
            new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
            isDirectory: false,
            ownerReadOnly: true);

    [SupportedOSPlatform("windows")]
    private static void AssertPrivateWindowsWritableFile(string path) =>
        AssertPrivateWindowsSecurity(
            new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
            isDirectory: false,
            ownerReadOnly: false);

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity CreatePrivateWindowsDirectorySecurity()
    {
        var owner = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("The test process does not have an owner SID.");
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var pair in GetExpectedWindowsRules(owner.Value, ownerReadOnly: false))
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(pair.Key),
                pair.Value,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity CreatePrivateWindowsReadOnlyFileSecurity()
    {
        var owner = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("The test process does not have an owner SID.");
        var security = new FileSecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var pair in GetExpectedWindowsRules(owner.Value, ownerReadOnly: true))
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(pair.Key),
                pair.Value,
                AccessControlType.Allow));
        }
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static void AssertPrivateWindowsSecurity(
        FileSystemSecurity security,
        bool isDirectory,
        bool ownerReadOnly = false)
    {
        var owner = WindowsIdentity.GetCurrent().User ??
            throw new InvalidOperationException("The test process does not have an owner SID.");
        var expected = GetExpectedWindowsRules(owner.Value, ownerReadOnly);
        Assert.Equal(owner, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);

        var rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        Assert.Equal(expected.Count, rules.Length);
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            var sid = ((SecurityIdentifier)rule.IdentityReference).Value;
            Assert.True(expected.TryGetValue(sid, out var rights));
            Assert.True(observed.Add(sid));
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(rights, rule.FileSystemRights);
            Assert.False(rule.IsInherited);
            Assert.Equal(PropagationFlags.None, rule.PropagationFlags);
            Assert.Equal(
                isDirectory
                    ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
                    : InheritanceFlags.None,
                rule.InheritanceFlags);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyDictionary<string, FileSystemRights> GetExpectedWindowsRules(
        string ownerSid,
        bool ownerReadOnly)
    {
        var rules = new Dictionary<string, FileSystemRights>(StringComparer.Ordinal)
        {
            [new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value] = FileSystemRights.FullControl,
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value] = FileSystemRights.FullControl
        };
        rules[ownerSid] = ownerReadOnly && !rules.ContainsKey(ownerSid)
            ? FileSystemRights.Read | FileSystemRights.Synchronize
            : FileSystemRights.FullControl;
        return rules;
    }

    private DockerClientTlsMaterialIdentityProvider CreateProvider(AgentExecutionOptions options) =>
        new(options, new FixedTimeProvider(Now), Path.Combine(_root, "snapshots"));

    private static AgentExecutionOptions CopyOptions(
        AgentExecutionOptions source,
        string? caPath = null) => new()
        {
            Backend = source.Backend,
            DockerExecutable = source.DockerExecutable,
            DockerHost = source.DockerHost,
            DockerTlsCaCertificatePath = caPath ?? source.DockerTlsCaCertificatePath,
            DockerTlsClientCertificatePath = source.DockerTlsClientCertificatePath,
            DockerTlsClientKeyPath = source.DockerTlsClientKeyPath,
            DockerCliConfigDirectory = source.DockerCliConfigDirectory
        };

    private static X509Certificate2 CreateCa(
        string subject,
        X509Certificate2? issuer = null,
        bool uniqueSubject = true)
    {
        var label = subject.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)
            ? subject[3..]
            : subject;
        label = new string(label.Where(char.IsAsciiLetterOrDigit).ToArray());
        if (label.Length == 0)
            throw new ArgumentException("CA subject must contain an ASCII letter or digit.", nameof(subject));
        if (uniqueSubject)
            label += RandomNumberGenerator.GetHexString(8);

        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={label}",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (issuer is null)
            return request.CreateSelfSigned(Now.AddDays(-30), Now.AddDays(30));

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        using var issued = request.Create(
            issuer,
            Now.AddDays(-5),
            Now.AddDays(5),
            serial);
        return issued.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 CreateClient(
        X509Certificate2 issuer,
        string subject,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null,
        X509KeyUsageFlags? keyUsage = X509KeyUsageFlags.DigitalSignature,
        IReadOnlyList<string>? enhancedKeyUsages = null,
        bool isCa = false,
        int keySize = 2048)
    {
        using var key = RSA.Create(keySize);
        var request = new CertificateRequest(
            subject,
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, false, 0, true));
        if (keyUsage is { } usage)
            request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
        var usages = new OidCollection();
        foreach (var oid in enhancedKeyUsages ?? [DockerClientTlsMaterialIdentityProvider.ClientAuthenticationOid])
            usages.Add(new Oid(oid));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        using var issued = request.Create(
            issuer,
            notBefore ?? Now.AddDays(-1),
            notAfter ?? Now.AddDays(1),
            serial);
        return issued.CopyWithPrivateKey(key);
    }

    private static string CertificatePem(X509Certificate2 certificate) =>
        PemEncoding.WriteString("CERTIFICATE", certificate.RawData);

    private static string JoinPem(string first, string second) =>
        first.TrimEnd() + "\n" + second.TrimStart();

    private static string PrivateKeyPem(X509Certificate2 certificate)
    {
        using var key = certificate.GetRSAPrivateKey() ??
            throw new InvalidOperationException("Expected an RSA private key.");
        return key.ExportPkcs8PrivateKeyPem();
    }

    private static string PublicKeyPem(X509Certificate2 certificate) =>
        PemEncoding.WriteString("PUBLIC KEY", certificate.PublicKey.ExportSubjectPublicKeyInfo());

    private static string EncryptedPrivateKeyPem(X509Certificate2 certificate)
    {
        using var key = certificate.GetRSAPrivateKey() ??
            throw new InvalidOperationException("Expected an RSA private key.");
        return key.ExportEncryptedPkcs8PrivateKeyPem(
            "test-password",
            new PbeParameters(
                PbeEncryptionAlgorithm.Aes256Cbc,
                HashAlgorithmName.SHA256,
                10_000));
    }

    private static void WriteText(string path, string contents, bool privateKey)
    {
        File.WriteAllText(path, contents, new UTF8Encoding(false));
        if (privateKey && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private sealed record StaleSnapshotResidue(string DirectoryPath, FileStream? OwnerLease);

    private sealed record Material(AgentExecutionOptions Options);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
