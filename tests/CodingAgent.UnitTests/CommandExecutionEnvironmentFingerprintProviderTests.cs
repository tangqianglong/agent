using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class CommandExecutionEnvironmentFingerprintProviderTests
{
    private static readonly string WorkingDirectory = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-environment-fingerprint-tests",
        "workspace");
    private const string WorkingDirectoryIdentity = "candidate-workspace/stable";

    private static readonly HostRuntimeIdentity Runtime = new(
        "Test OS 1.0",
        "X64",
        "X64",
        ".NET 10.0.0",
        "win-x64",
        "10.0.0",
        true,
        true);

    [Fact]
    public void Compute_HostEnvironmentIsStableAcrossSourceEnumerationOrder()
    {
        var first = HostProvider(
            ("PATH", @"C:\dotnet;C:\tools"),
            ("DOTNET_ROOT", @"C:\dotnet"),
            ("NUGET_PACKAGES", @"C:\packages"));
        var second = HostProvider(
            ("NUGET_PACKAGES", @"C:\packages"),
            ("DOTNET_ROOT", @"C:\dotnet"),
            ("PATH", @"C:\dotnet;C:\tools"));

        var firstFingerprint = first.Compute(Command("build"), WorkingDirectoryIdentity);
        var secondFingerprint = second.Compute(Command("build"), WorkingDirectoryIdentity);

        Assert.Equal(CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion, firstFingerprint.SchemaVersion);
        Assert.Equal("host", firstFingerprint.Backend);
        Assert.Equal(firstFingerprint, secondFingerprint);
    }

    [Fact]
    public void Compute_HostInheritedEnvironmentResetChangesFingerprintAndUsesV5Descriptor()
    {
        var provider = HostProvider(("PATH", @"C:\dotnet"));
        var inherited = provider.Compute(Command("build"), WorkingDirectoryIdentity);
        var cleared = provider.Compute(
            Command("build") with { ClearInheritedEnvironment = true },
            WorkingDirectoryIdentity);

        Assert.Equal("command-execution-environment/host/v5",
            DurableCommandExecutionContractProtocol.HostEnvironmentDescriptorContractId);
        Assert.NotEqual(inherited.Sha256, cleared.Sha256);
    }

    [Theory]
    [InlineData("PATH")]
    [InlineData("DOTNET_ROOT")]
    [InlineData("NUGET_PACKAGES")]
    [InlineData("NUGET_HTTP_CACHE_PATH")]
    public void Compute_HostCriticalEnvironmentChange_ChangesFingerprint(string variableName)
    {
        var baseline = HostProvider((variableName, @"C:\environment-a")).Compute(Command("build"), WorkingDirectoryIdentity);
        var changed = HostProvider((variableName, @"C:\environment-b")).Compute(Command("build"), WorkingDirectoryIdentity);

        Assert.NotEqual(baseline.Sha256, changed.Sha256);
    }

    [Fact]
    public void Compute_HostExecutableIdentityChanges_ChangeFingerprint()
    {
        var environment = new[] { Pair("PATH", @"C:\dotnet") };
        var baselineIdentity = DefaultHostExecutableIdentity;
        var baseline = HostProvider(Runtime, environment, executableIdentity: baselineIdentity)
            .Compute(Command("build"), WorkingDirectoryIdentity);
        var variants = new[]
        {
            baselineIdentity with { ExecutableName = "dotnet-alt" },
            baselineIdentity with { PathSha256 = new string('c', 64) },
            baselineIdentity with { ContentSha256 = new string('d', 64) },
            baselineIdentity with { Length = baselineIdentity.Length + 1 }
        };

        foreach (var identity in variants)
        {
            var changed = HostProvider(Runtime, environment, executableIdentity: identity)
                .Compute(Command("build"), WorkingDirectoryIdentity);
            Assert.NotEqual(baseline.Sha256, changed.Sha256);
        }
    }

    [Fact]
    public void Compute_HostExecutablePathAndVerificationFailureAreNotExposed()
    {
        const string secretPath = @"C:\private\production\dotnet.exe";
        var identity = DefaultHostExecutableIdentity with { Path = secretPath };
        var fingerprint = HostProvider(
                Runtime,
                [Pair("PATH", @"C:\dotnet")],
                executableIdentity: identity)
            .Compute(Command("build"), WorkingDirectoryIdentity);
        var failingProvider = HostProvider(
            Runtime,
            [Pair("PATH", @"C:\dotnet")],
            hostExecutableIdentityProvider: new ThrowingHostExecutableIdentityProvider(
                new IOException("could not read " + secretPath)));

        var error = Assert.Throws<DurableOperationIntegrityException>(() =>
            failingProvider.Compute(Command("build"), WorkingDirectoryIdentity));

        Assert.DoesNotContain(secretPath, fingerprint.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretPath, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComputeTarget_DockerBindsHostGitPathContentAndLengthIdentity()
    {
        var baselineIdentity = DefaultGitHostExecutableIdentity;
        var baseline = DockerProvider(
                DockerOptions(),
                hostExecutableIdentityProvider: new FixedHostExecutableIdentityProvider(baselineIdentity))
            .ComputeTarget();
        var variants = new[]
        {
            baselineIdentity with { PathSha256 = new string('c', 64) },
            baselineIdentity with { ContentSha256 = new string('d', 64) },
            baselineIdentity with { Length = baselineIdentity.Length + 1 }
        };

        Assert.Equal(CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion, baseline.SchemaVersion);
        Assert.Equal(CommandTargetEnvironmentContractProtocol.DescriptorContractId, baseline.DescriptorContractId);
        foreach (var identity in variants)
        {
            var changed = DockerProvider(
                    DockerOptions(),
                    hostExecutableIdentityProvider: new FixedHostExecutableIdentityProvider(identity))
                .ComputeTarget();
            Assert.NotEqual(baseline.Sha256, changed.Sha256);
        }
    }

    [Fact]
    public void CreateTargetDescriptor_DockerContainsOnlyHashedGitIdentityAndNeverRawPath()
    {
        const string secretPath = @"C:\private\production\git.exe";
        var identity = DefaultGitHostExecutableIdentity with { Path = secretPath };
        var provider = DockerProvider(
            DockerOptions(),
            hostExecutableIdentityProvider: new FixedHostExecutableIdentityProvider(identity));

        var descriptor = provider.CreateTargetDescriptor();
        var fingerprint = provider.ComputeTarget();

        var executable = Assert.Single(descriptor.Host!.Executables);
        Assert.Equal("git", executable.Name);
        Assert.Equal(identity.PathSha256, executable.PathSha256);
        Assert.Equal(identity.ContentSha256, executable.ContentSha256);
        Assert.Equal(identity.Length, executable.Length);
        Assert.DoesNotContain(secretPath, descriptor.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretPath, fingerprint.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComputeTarget_DockerGitVerificationFailureFailsClosedWithoutLeakingPath()
    {
        const string secretPath = @"C:\private\production\git.exe";
        var provider = DockerProvider(
            DockerOptions(),
            hostExecutableIdentityProvider: new ThrowingHostExecutableIdentityProvider(
                new IOException("could not read " + secretPath)));

        var error = Assert.Throws<DurableOperationIntegrityException>(() => provider.ComputeTarget());

        Assert.Contains("host executable identity verification failed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretPath, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateTargetDescriptor_HostBindsDotnetAndGitInCanonicalOrder()
    {
        var provider = HostProvider(
            Runtime,
            [Pair("PATH", @"C:\dotnet")],
            hostExecutableIdentityProvider: new NamedHostExecutableIdentityProvider(
                DefaultHostExecutableIdentity,
                DefaultGitHostExecutableIdentity));

        var descriptor = provider.CreateTargetDescriptor();

        Assert.Equal(
            ["dotnet", "git"],
            descriptor.Host!.Executables.Select(executable => executable.Name).ToArray());
        Assert.Null(descriptor.Docker);
    }

    [Fact]
    public void Compute_HostRuntimeChange_ChangesFingerprint()
    {
        var environment = new[] { Pair("PATH", @"C:\dotnet") };
        var baseline = HostProvider(Runtime, environment).Compute(Command("build"), WorkingDirectoryIdentity);
        var changedRuntime = Runtime with { RuntimeVersion = "10.0.1" };
        var changed = HostProvider(changedRuntime, environment).Compute(Command("build"), WorkingDirectoryIdentity);

        Assert.NotEqual(baseline.Sha256, changed.Sha256);
    }

    [Fact]
    public void Compute_DockerExecutableIdentityChanges_ChangeFingerprint()
    {
        var options = DockerOptions();
        var baselineIdentity = DockerExecutableIdentityTestFixture.Create(options.DockerExecutable);
        var baseline = DockerProvider(
                options,
                dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(baselineIdentity))
            .Compute(Command("build"), WorkingDirectoryIdentity);
        var variants = new[]
        {
            baselineIdentity with { ExecutableName = "docker-alt" },
            baselineIdentity with { PathSha256 = new string('c', 64) },
            baselineIdentity with { ContentSha256 = new string('e', 64) },
            baselineIdentity with { Length = baselineIdentity.Length + 1 }
        };

        Assert.Equal(
            "command-execution-environment/docker/v11",
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId);
        foreach (var identity in variants)
        {
            var changed = DockerProvider(
                    options,
                    dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(identity))
                .Compute(Command("build"), WorkingDirectoryIdentity);
            Assert.NotEqual(baseline.Sha256, changed.Sha256);
        }
    }

    [Fact]
    public void ComputeTarget_DockerExecutableIdentityChanges_ChangeFingerprintOrFailClosed()
    {
        var options = DockerOptions();
        var baselineIdentity = DockerExecutableIdentityTestFixture.Create(options.DockerExecutable);
        var baseline = DockerProvider(
                options,
                dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(baselineIdentity))
            .ComputeTarget();
        var digestAndLengthVariants = new[]
        {
            baselineIdentity with { PathSha256 = new string('c', 64) },
            baselineIdentity with { ContentSha256 = new string('e', 64) },
            baselineIdentity with { Length = baselineIdentity.Length + 1 }
        };

        Assert.Equal(CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion, baseline.SchemaVersion);
        Assert.Equal(CommandTargetEnvironmentContractProtocol.DescriptorContractId, baseline.DescriptorContractId);
        foreach (var identity in digestAndLengthVariants)
        {
            var changed = DockerProvider(
                    options,
                    dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(identity))
                .ComputeTarget();
            Assert.NotEqual(baseline.Sha256, changed.Sha256);
        }

        Assert.Throws<DurableOperationIntegrityException>(() => DockerProvider(
                options,
                dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(
                    baselineIdentity with { ExecutableName = "docker-alt" }))
            .ComputeTarget());
    }

    [Fact]
    public void DockerExecutableRawPathIsExcludedFromDescriptorsAndFingerprints()
    {
        const string secretPath = @"C:\private\production\docker.exe";
        var options = DockerOptions();
        var baselineIdentity = DockerExecutableIdentityTestFixture.Create(options.DockerExecutable);
        var relocatedIdentity = baselineIdentity with { Path = secretPath };
        var baselineProvider = DockerProvider(
            options,
            dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(baselineIdentity));
        var relocatedProvider = DockerProvider(
            options,
            dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(relocatedIdentity));

        var baselineAction = baselineProvider.Compute(Command("build"), WorkingDirectoryIdentity);
        var relocatedAction = relocatedProvider.Compute(Command("build"), WorkingDirectoryIdentity);
        var baselineTarget = baselineProvider.ComputeTarget();
        var relocatedTarget = relocatedProvider.ComputeTarget();
        var descriptor = relocatedProvider.CreateTargetDescriptor();

        Assert.Equal(baselineAction, relocatedAction);
        Assert.Equal(baselineTarget, relocatedTarget);
        Assert.Equal(
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            descriptor.Docker!.EnvironmentDescriptorContractId);
        Assert.Equal(baselineIdentity.PathSha256, descriptor.Docker.DockerExecutablePathSha256);
        Assert.DoesNotContain(secretPath, descriptor.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretPath, relocatedAction.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretPath, relocatedTarget.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DockerExecutableVerificationFailureFailsClosedWithoutLeakingPath()
    {
        const string secretPath = @"C:\private\production\docker.exe";
        var provider = DockerProvider(
            DockerOptions(),
            dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(
                failure: new IOException("could not read " + secretPath)));

        var actionError = Assert.Throws<DurableOperationIntegrityException>(() =>
            provider.Compute(Command("build"), WorkingDirectoryIdentity));
        var targetError = Assert.Throws<DurableOperationIntegrityException>(() => provider.ComputeTarget());

        Assert.Contains("Docker executable identity could not be verified", actionError.Message, StringComparison.Ordinal);
        Assert.Contains("Docker executable identity could not be verified", targetError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, actionError.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretPath, targetError.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compute_DockerCriticalConfigurationChanges_ChangeFingerprint()
    {
        var baselineOptions = DockerOptions();
        var baseline = DockerProvider(baselineOptions).Compute(Command("build"), WorkingDirectoryIdentity);
        var variants = new List<AgentExecutionOptions>
        {
            DockerOptions(dockerExecutable: AlternateDockerExecutablePath),
            DockerOptions(dockerImage: "mcr.microsoft.com/dotnet/sdk:10.0@sha256:" + new string('b', 64)),
            DockerOptions(dockerInstanceId: "production-secondary"),
            DockerOptions(dockerExpectedDaemonId: "daemon-secondary"),
            DockerOptions(containerWorkspacePath: "/source"),
            DockerOptions(containerCachePath: "/home/cache"),
            DockerOptions(containerUser: "1655:1655"),
            DockerOptions(networkMode: "build-egress"),
            DockerOptions(pullPolicy: "missing"),
            DockerOptions(dockerLogMaxSizeMegabytes: baselineOptions.DockerLogMaxSizeMegabytes + 1),
            DockerOptions(dockerLogMaxFiles: baselineOptions.DockerLogMaxFiles + 1),
            DockerOptions(cpuLimit: 3m),
            DockerOptions(memoryLimitBytes: baselineOptions.MemoryLimitBytes + 1),
            DockerOptions(pidsLimit: baselineOptions.PidsLimit + 1),
            DockerOptions(tempFileSystemBytes: baselineOptions.TempFileSystemBytes + 1),
            DockerOptions(readOnlyRootFileSystem: false)
        };

        foreach (var options in variants)
        {
            var changed = DockerProvider(options).Compute(Command("build"), WorkingDirectoryIdentity);
            Assert.NotEqual(baseline.Sha256, changed.Sha256);
        }
    }

    [Fact]
    public void Compute_CommandSettlementPolicyChangesHostAndDockerFingerprints()
    {
        var baselinePolicy = new AgentOptions
        {
            CommandTimeoutSeconds = 180,
            MaxCommandOutputLength = 100_000
        };
        var timeoutPolicy = new AgentOptions
        {
            CommandTimeoutSeconds = 181,
            MaxCommandOutputLength = 100_000
        };
        var outputPolicy = new AgentOptions
        {
            CommandTimeoutSeconds = 180,
            MaxCommandOutputLength = 100_001
        };
        var environment = new[] { Pair("PATH", @"C:\dotnet") };

        var hostBaseline = HostProvider(Runtime, environment, baselinePolicy)
            .Compute(Command("build"), WorkingDirectoryIdentity);
        var hostTimeout = HostProvider(Runtime, environment, timeoutPolicy)
            .Compute(Command("build"), WorkingDirectoryIdentity);
        var hostOutput = HostProvider(Runtime, environment, outputPolicy)
            .Compute(Command("build"), WorkingDirectoryIdentity);
        var dockerBaseline = DockerProvider(DockerOptions(), baselinePolicy)
            .Compute(Command("build"), WorkingDirectoryIdentity);
        var dockerTimeout = DockerProvider(DockerOptions(), timeoutPolicy)
            .Compute(Command("build"), WorkingDirectoryIdentity);
        var dockerOutput = DockerProvider(DockerOptions(), outputPolicy)
            .Compute(Command("build"), WorkingDirectoryIdentity);

        Assert.NotEqual(hostBaseline.Sha256, hostTimeout.Sha256);
        Assert.NotEqual(hostBaseline.Sha256, hostOutput.Sha256);
        Assert.NotEqual(dockerBaseline.Sha256, dockerTimeout.Sha256);
        Assert.NotEqual(dockerBaseline.Sha256, dockerOutput.Sha256);
    }

    [Fact]
    public void Compute_ExplicitTimeoutIgnoresDefaultTimeoutButStillBindsOutputPolicy()
    {
        var command = Command("build") with { Timeout = TimeSpan.FromSeconds(45) };
        var baseline = DockerProvider(
                DockerOptions(),
                new AgentOptions { CommandTimeoutSeconds = 180, MaxCommandOutputLength = 100_000 })
            .Compute(command, WorkingDirectoryIdentity);
        var defaultTimeoutChanged = DockerProvider(
                DockerOptions(),
                new AgentOptions { CommandTimeoutSeconds = 300, MaxCommandOutputLength = 100_000 })
            .Compute(command, WorkingDirectoryIdentity);
        var outputChanged = DockerProvider(
                DockerOptions(),
                new AgentOptions { CommandTimeoutSeconds = 180, MaxCommandOutputLength = 100_001 })
            .Compute(command, WorkingDirectoryIdentity);

        Assert.Equal(baseline, defaultTimeoutChanged);
        Assert.NotEqual(baseline.Sha256, outputChanged.Sha256);
    }

    [Fact]
    public void Compute_CommandSettlementPolicyIsFrozenAtProviderConstruction()
    {
        var policy = new AgentOptions
        {
            CommandTimeoutSeconds = 180,
            MaxCommandOutputLength = 100_000
        };
        var provider = DockerProvider(DockerOptions(), policy);
        var before = provider.Compute(Command("build"), WorkingDirectoryIdentity);

        policy.CommandTimeoutSeconds = 300;
        policy.MaxCommandOutputLength = 1;
        var after = provider.Compute(Command("build"), WorkingDirectoryIdentity);

        Assert.Equal(before, after);
    }

    [Fact]
    public void Compute_DockerRestoreUsesRestoreNetworkAndPreservesEntireImageDigest()
    {
        var firstOptions = DockerOptions(restoreNetworkMode: "nuget-egress");
        var first = DockerProvider(firstOptions).Compute(Command("restore"), WorkingDirectoryIdentity);

        var changedNetwork = DockerProvider(DockerOptions(restoreNetworkMode: "nuget-egress-2"))
            .Compute(Command("restore"), WorkingDirectoryIdentity);
        var digest = firstOptions.DockerImage;
        var changedDigest = digest[..^1] + (digest[^1] == 'a' ? 'b' : 'a');
        var changedImage = DockerProvider(DockerOptions(dockerImage: changedDigest))
            .Compute(Command("restore"), WorkingDirectoryIdentity);

        Assert.NotEqual(first.Sha256, changedNetwork.Sha256);
        Assert.NotEqual(first.Sha256, changedImage.Sha256);
    }

    [Fact]
    public void Compute_PhysicalMountPathDoesNotChangeFingerprintButLogicalIdentityDoes()
    {
        var provider = HostProvider(("PATH", @"C:\dotnet"));
        var firstCommand = new ShellCommand(
            "dotnet",
            ["build", "--nologo"],
            Path.Combine(Path.GetTempPath(), "worker-a", "random-session"));
        var takeoverCommand = firstCommand with
        {
            WorkingDirectory = Path.Combine(Path.GetTempPath(), "worker-b", "different-session")
        };

        var first = provider.Compute(firstCommand, WorkingDirectoryIdentity);
        var takeover = provider.Compute(takeoverCommand, WorkingDirectoryIdentity);
        var differentLogicalWorkspace = provider.Compute(
            takeoverCommand,
            "candidate-workspace/different");

        Assert.Equal(first, takeover);
        Assert.NotEqual(first.Sha256, differentLogicalWorkspace.Sha256);
    }

    [Fact]
    public void Compute_DoesNotExposeSensitiveHostValues()
    {
        const string secret = "production-secret-token-7d8f";
        var provider = HostProvider(
            ("PATH", @"C:\safe"),
            ("NUGET_CREDENTIALPROVIDERS_PATH", @"C:\private\" + secret));

        var fingerprint = provider.Compute(Command("build"), WorkingDirectoryIdentity);
        var visible = fingerprint.ToString();

        Assert.DoesNotContain(secret, visible, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\private", visible, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(64, fingerprint.Sha256.Length);
        Assert.All(fingerprint.Sha256, character => Assert.True(char.IsAsciiHexDigit(character)));
    }

    [Fact]
    public void Compute_OversizedOrIllegalHostValue_FailsClosedWithoutLeakingValue()
    {
        var oversized = "secret-" + new string(
            'x',
            CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentValueCharacters);
        var oversizedProvider = HostProvider(("PATH", oversized));

        var oversizedError = Assert.Throws<DurableOperationIntegrityException>(() =>
            oversizedProvider.Compute(Command("build"), WorkingDirectoryIdentity));
        var illegalError = Assert.Throws<DurableOperationIntegrityException>(() =>
            HostProvider(("DOTNET_ROOT", "secret\nvalue")).Compute(Command("build"), WorkingDirectoryIdentity));

        Assert.DoesNotContain(oversized, oversizedError.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret\nvalue", illegalError.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Compute_EnvironmentSourceExceedsMaximumEntryCount_FailsClosed()
    {
        var source = Enumerable.Range(
                0,
                CommandExecutionEnvironmentFingerprintLimits.MaximumSourceEnvironmentVariables + 1)
            .Select(index => Pair($"IGNORED_{index}", null))
            .ToArray();
        var provider = HostProvider(Runtime, source);

        var error = Assert.Throws<DurableOperationIntegrityException>(() =>
            provider.Compute(Command("build"), WorkingDirectoryIdentity));

        Assert.Contains("entry count", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("NEVER")]
    [InlineData("Never")]
    public void Compute_NonCanonicalDockerPullPolicy_FailsClosed(string pullPolicy)
    {
        var error = Assert.Throws<DurableOperationIntegrityException>(() =>
            DockerProvider(DockerOptions(pullPolicy: pullPolicy))
                .Compute(Command("build"), WorkingDirectoryIdentity));

        Assert.Contains(nameof(AgentExecutionOptions.PullPolicy), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compute_MalformedDigestBearingDockerImage_FailsClosed()
    {
        var error = Assert.Throws<DurableOperationIntegrityException>(() =>
            DockerProvider(DockerOptions(
                    dockerImage: "mcr.microsoft.com/dotnet/sdk:10.0@sha256:x"))
                .Compute(Command("build"), WorkingDirectoryIdentity));

        Assert.Contains(nameof(AgentExecutionOptions.DockerImage), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compute_InvalidOrOversizedDockerConfiguration_FailsClosed()
    {
        var illegal = DockerOptions(dockerImage: "registry/image:tag\nmalformed");
        var invalidInstance = DockerOptions(dockerInstanceId: "INVALID_INSTANCE");
        var oversized = DockerOptions(dockerExecutable: new string(
            'd',
            CommandExecutionEnvironmentFingerprintLimits.MaximumConfigurationValueCharacters + 1));
        var invalidDaemonId = DockerOptions(dockerExpectedDaemonId: "secret\ndaemon");

        Assert.Throws<DurableOperationIntegrityException>(() =>
            DockerProvider(illegal).Compute(Command("build"), WorkingDirectoryIdentity));
        Assert.Throws<DurableOperationIntegrityException>(() =>
            DockerProvider(invalidInstance).Compute(Command("build"), WorkingDirectoryIdentity));
        var daemonError = Assert.Throws<DurableOperationIntegrityException>(() =>
            DockerProvider(invalidDaemonId).Compute(Command("build"), WorkingDirectoryIdentity));
        Assert.Throws<DurableOperationIntegrityException>(() =>
            DockerProvider(oversized).Compute(Command("build"), WorkingDirectoryIdentity));
        Assert.DoesNotContain("secret", daemonError.ToString(), StringComparison.Ordinal);
    }

    private static CommandExecutionEnvironmentFingerprintProvider HostProvider(
        params (string Name, string? Value)[] environment) =>
        HostProvider(Runtime, environment.Select(pair => Pair(pair.Name, pair.Value)));

    private static CommandExecutionEnvironmentFingerprintProvider HostProvider(
        HostRuntimeIdentity runtime,
        IEnumerable<KeyValuePair<string, string?>> environment,
        AgentOptions? agentOptions = null,
        HostExecutableIdentity? executableIdentity = null,
        IHostExecutableIdentityProvider? hostExecutableIdentityProvider = null)
    {
        var snapshot = environment.ToArray();
        return new CommandExecutionEnvironmentFingerprintProvider(
            new AgentExecutionOptions { Backend = "Host" },
            agentOptions ?? new AgentOptions(),
            runtime,
            () => snapshot,
            hostExecutableIdentityProvider ?? new FixedHostExecutableIdentityProvider(
                executableIdentity ?? DefaultHostExecutableIdentity));
    }

    private static CommandExecutionEnvironmentFingerprintProvider DockerProvider(
        AgentExecutionOptions options,
        AgentOptions? agentOptions = null,
        IHostExecutableIdentityProvider? hostExecutableIdentityProvider = null,
        IDockerExecutableIdentityProvider? dockerExecutableIdentityProvider = null) =>
        new(
            options,
            agentOptions ?? new AgentOptions(),
            Runtime,
            () => [],
            hostExecutableIdentityProvider ??
            new FixedHostExecutableIdentityProvider(DefaultGitHostExecutableIdentity),
            dockerExecutableIdentityProvider ?? new FixedDockerExecutableIdentityProvider(
                DockerExecutableIdentityTestFixture.Create(options.DockerExecutable)),
            new FixedDockerClientTlsMaterialIdentityProvider(options));

    private static readonly HostExecutableIdentity DefaultHostExecutableIdentity = new(
        "dotnet",
        OperatingSystem.IsWindows() ? @"C:\Program Files\dotnet\dotnet.exe" : "/usr/bin/dotnet",
        new string('a', 64),
        new string('b', 64),
        123_456);

    private static readonly HostExecutableIdentity DefaultGitHostExecutableIdentity = new(
        "git",
        OperatingSystem.IsWindows() ? @"C:\Program Files\Git\cmd\git.exe" : "/usr/bin/git",
        new string('6', 64),
        new string('7', 64),
        234_567);

    private static ShellCommand Command(string verb) =>
        new("dotnet", [verb, "--nologo"], WorkingDirectory);

    private static KeyValuePair<string, string?> Pair(string name, string? value) => new(name, value);

    private sealed class FixedHostExecutableIdentityProvider(HostExecutableIdentity identity)
        : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable) => identity;
    }

    private sealed class ThrowingHostExecutableIdentityProvider(Exception exception)
        : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable) => throw exception;
    }

    private sealed class NamedHostExecutableIdentityProvider(
        params HostExecutableIdentity[] identities) : IHostExecutableIdentityProvider
    {
        private readonly IReadOnlyDictionary<string, HostExecutableIdentity> _identities =
            identities.ToDictionary(identity => identity.ExecutableName, StringComparer.OrdinalIgnoreCase);

        public HostExecutableIdentity ResolveAndVerify(string executable) =>
            _identities.TryGetValue(Path.GetFileNameWithoutExtension(executable), out var identity)
                ? identity
                : throw new InvalidOperationException("Host executable identity verification failed.");
    }

    private static string AlternateDockerExecutablePath => OperatingSystem.IsWindows()
        ? @"C:\Reviewed\Docker\docker.exe"
        : "/opt/reviewed/docker";

    private static AgentExecutionOptions DockerOptions(
        string? dockerExecutable = null,
        string? dockerImage = null,
        string dockerInstanceId = "production-primary",
        string dockerExpectedDaemonId = "daemon-primary",
        string containerWorkspacePath = "/workspace",
        string containerCachePath = "/home/app",
        string containerUser = "1654:1654",
        string networkMode = "none",
        string restoreNetworkMode = "none",
        string pullPolicy = "never",
        string dockerLogDriver = "local",
        int dockerLogMaxSizeMegabytes = 2,
        int dockerLogMaxFiles = 1,
        decimal cpuLimit = 2m,
        long memoryLimitBytes = 2_147_483_648,
        int pidsLimit = 256,
        long tempFileSystemBytes = 536_870_912,
        bool readOnlyRootFileSystem = true) => new()
        {
            Backend = "Docker",
            DockerExecutable = dockerExecutable ?? DockerExecutableIdentityTestFixture.CanonicalPath,
            DockerImage = dockerImage ?? "mcr.microsoft.com/dotnet/sdk:10.0@sha256:" + new string('a', 64),
            DockerInstanceId = dockerInstanceId,
            DockerExpectedDaemonId = dockerExpectedDaemonId,
            ContainerWorkspacePath = containerWorkspacePath,
            ContainerCachePath = containerCachePath,
            ContainerUser = containerUser,
            NetworkMode = networkMode,
            RestoreNetworkMode = restoreNetworkMode,
            PullPolicy = pullPolicy,
            DockerLogDriver = dockerLogDriver,
            DockerLogMaxSizeMegabytes = dockerLogMaxSizeMegabytes,
            DockerLogMaxFiles = dockerLogMaxFiles,
            CpuLimit = cpuLimit,
            MemoryLimitBytes = memoryLimitBytes,
            PidsLimit = pidsLimit,
            TempFileSystemBytes = tempFileSystemBytes,
            ReadOnlyRootFileSystem = readOnlyRootFileSystem
        };
}
