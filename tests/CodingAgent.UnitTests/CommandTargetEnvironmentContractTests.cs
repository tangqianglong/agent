using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

namespace CodingAgent.UnitTests;

public sealed class CommandTargetEnvironmentContractTests
{
    [Fact]
    public void Create_DockerTargetRequiresHostGitAndDockerDescriptors()
    {
        var descriptor = CommandTargetEnvironmentTestFixture.ValidDockerDescriptor();

        var fingerprint = CommandTargetEnvironmentContractProtocol.Create(descriptor);

        Assert.Equal(CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion, fingerprint.SchemaVersion);
        Assert.Equal(CommandTargetEnvironmentContractProtocol.DescriptorContractId, fingerprint.DescriptorContractId);
        Assert.True(CommandTargetEnvironmentContractProtocol.IsCurrent(fingerprint));
        Assert.Throws<DurableOperationIntegrityException>(() =>
            CommandTargetEnvironmentContractProtocol.Create(descriptor with { Host = null }));
        Assert.Throws<DurableOperationIntegrityException>(() =>
            CommandTargetEnvironmentContractProtocol.Create(descriptor with { Docker = null }));
    }

    [Fact]
    public void Create_HostTargetRequiresCanonicalDotnetThenGitExecutableIdentities()
    {
        var descriptor = CommandTargetEnvironmentTestFixture.ValidHostTargetDescriptor();
        var baseline = CommandTargetEnvironmentContractProtocol.Create(descriptor);
        var host = descriptor.Host!;
        var dotnet = host.Executables[0];
        var git = host.Executables[1];
        var invalidLists = new IReadOnlyList<CommandTargetHostExecutableDescriptor>[]
        {
            [dotnet],
            [git, dotnet],
            [git, git],
            [dotnet, dotnet]
        };

        Assert.True(CommandTargetEnvironmentContractProtocol.IsCurrent(baseline));
        foreach (var executables in invalidLists)
        {
            var invalid = descriptor with { Host = host with { Executables = executables } };
            Assert.Throws<DurableOperationIntegrityException>(() =>
                CommandTargetEnvironmentContractProtocol.Create(invalid));
        }
    }

    [Fact]
    public void Create_HostExecutableIdentityRejectsNonCanonicalDigestNameAndLength()
    {
        var descriptor = CommandTargetEnvironmentTestFixture.ValidDockerDescriptor();
        var host = descriptor.Host!;
        var git = host.Executables.Single();
        var variants = new[]
        {
            git with { Name = "GIT" },
            git with { Name = "git.exe" },
            git with { PathSha256 = new string('A', 64) },
            git with { ContentSha256 = "not-a-digest" },
            git with { Length = 0 },
            git with { Length = CommandTargetEnvironmentContractProtocol.MaximumHostExecutableLengthBytes + 1 }
        };

        foreach (var executable in variants)
        {
            var invalid = descriptor with
            {
                Host = host with { Executables = [executable] }
            };
            Assert.Throws<DurableOperationIntegrityException>(() =>
                CommandTargetEnvironmentContractProtocol.Create(invalid));
        }
    }

    [Fact]
    public void Create_DockerTargetAcceptsCanonicalExplicitAndInheritedClientProfiles()
    {
        var explicitDescriptor = CommandTargetEnvironmentTestFixture.ValidDockerDescriptor();
        var explicitFingerprint = CommandTargetEnvironmentContractProtocol.Create(explicitDescriptor);
        var inheritedDocker = explicitDescriptor.Docker! with
        {
            DockerClientProfile = AgentExecutionOptions.InheritedDockerClientProfile,
            DockerHostSha256 = null,
            DockerTlsCaCertificatePathSha256 = null,
            DockerTlsClientCertificatePathSha256 = null,
            DockerTlsClientKeyPathSha256 = null,
            DockerTlsCaCertificateBundleSha256 = null,
            DockerTlsCaCertificateCount = null,
            DockerTlsClientCertificateBundleSha256 = null,
            DockerTlsClientCertificateCount = null,
            DockerTlsClientLeafCertificateSha256 = null,
            DockerTlsClientPublicKeySpkiSha256 = null,
            DockerExpectedServerLeafCertificateSha256 = null,
            DockerExpectedServerPublicKeySpkiSha256 = null,
            DockerCliConfigDirectorySha256 = null,
            DockerTlsVerify = false,
            ClearInheritedEnvironment = false
        };

        var inheritedFingerprint = CommandTargetEnvironmentContractProtocol.Create(
            explicitDescriptor with { Docker = inheritedDocker });

        Assert.True(CommandTargetEnvironmentContractProtocol.IsCurrent(explicitFingerprint));
        Assert.True(CommandTargetEnvironmentContractProtocol.IsCurrent(inheritedFingerprint));
        Assert.NotEqual(explicitFingerprint.Sha256, inheritedFingerprint.Sha256);
    }

    [Fact]
    public void Create_DockerTargetRejectsProfileIdentityAndIsolationMutations()
    {
        var descriptor = CommandTargetEnvironmentTestFixture.ValidDockerDescriptor();
        var docker = descriptor.Docker!;
        var inherited = docker with
        {
            DockerClientProfile = AgentExecutionOptions.InheritedDockerClientProfile,
            DockerHostSha256 = null,
            DockerTlsCaCertificatePathSha256 = null,
            DockerTlsClientCertificatePathSha256 = null,
            DockerTlsClientKeyPathSha256 = null,
            DockerTlsCaCertificateBundleSha256 = null,
            DockerTlsCaCertificateCount = null,
            DockerTlsClientCertificateBundleSha256 = null,
            DockerTlsClientCertificateCount = null,
            DockerTlsClientLeafCertificateSha256 = null,
            DockerTlsClientPublicKeySpkiSha256 = null,
            DockerExpectedServerLeafCertificateSha256 = null,
            DockerExpectedServerPublicKeySpkiSha256 = null,
            DockerCliConfigDirectorySha256 = null,
            DockerTlsVerify = false,
            ClearInheritedEnvironment = false
        };
        var variants = new[]
        {
            docker with { DockerClientProfile = "EXPLICIT-MTLS" },
            docker with { DockerHostSha256 = null },
            docker with { DockerTlsCaCertificatePathSha256 = new string('A', 64) },
            docker with { DockerTlsClientCertificatePathSha256 = null },
            docker with { DockerTlsClientKeyPathSha256 = "not-a-digest" },
            docker with { DockerExpectedServerLeafCertificateSha256 = null },
            docker with { DockerExpectedServerPublicKeySpkiSha256 = new string('A', 64) },
            docker with { DockerCliConfigDirectorySha256 = null },
            docker with { DockerTlsVerify = false },
            docker with { ClearInheritedEnvironment = false },
            inherited with { DockerHostSha256 = new string('4', 64) },
            inherited with { DockerTlsVerify = true },
            inherited with { ClearInheritedEnvironment = true }
        };

        foreach (var invalidDocker in variants)
        {
            Assert.Throws<DurableOperationIntegrityException>(() =>
                CommandTargetEnvironmentContractProtocol.Create(
                    descriptor with { Docker = invalidDocker }));
        }
    }

    [Fact]
    public void IsCurrent_RejectsHistoricalV2Fingerprint()
    {
        var historical = new CommandTargetEnvironmentFingerprint(
            CommandTargetEnvironmentContractProtocol.PreviousSchemaVersion,
            CommandTargetEnvironmentContractProtocol.PreviousDescriptorContractId,
            new string('a', 64));

        Assert.False(CommandTargetEnvironmentContractProtocol.IsCurrent(historical));
    }
}
