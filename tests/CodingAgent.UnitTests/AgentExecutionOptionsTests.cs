using CodingAgent.Application.Configuration;

namespace CodingAgent.UnitTests;

public sealed class AgentExecutionOptionsTests
{
    public static TheoryData<string?> ValidDockerInstanceIds => new()
    {
        "a",
        "0",
        "controller-a",
        "controller.a_b-9",
        new string('a', AgentExecutionOptions.MaximumDockerInstanceIdLength)
    };


    public static TheoryData<string?> ValidDockerDaemonIds => new()
    {
        "01234567-89ab-cdef-0123-456789abcdef",
        "ABC:DEF:0123",
        "opaque/daemon+identity=1",
        " opaque identity with spaces ",
        new string('d', AgentExecutionOptions.MaximumDockerDaemonIdLength)
    };

    public static TheoryData<string?> InvalidDockerDaemonIds => new()
    {
        null,
        string.Empty,
        "contains\ttab",
        "contains\nnewline",
        new string('d', AgentExecutionOptions.MaximumDockerDaemonIdLength + 1)
    };

    public static TheoryData<string?> InvalidDockerInstanceIds => new()
    {
        null,
        string.Empty,
        "Controller-A",
        "-leading",
        "trailing-",
        ".leading",
        "trailing.",
        "_leading",
        "trailing_",
        "contains space",
        "slash/value",
        "colon:value",
        new string('a', AgentExecutionOptions.MaximumDockerInstanceIdLength + 1)
    };

    [Theory]
    [MemberData(nameof(ValidDockerInstanceIds))]
    public void DockerInstanceIdGrammar_AcceptsStableLowerCaseDeploymentIdentity(string? value)
    {
        Assert.True(AgentExecutionOptions.IsValidDockerInstanceId(value));
    }

    [Theory]
    [MemberData(nameof(InvalidDockerInstanceIds))]
    public void DockerInstanceIdGrammar_RejectsUnsafeOrUnstableIdentity(string? value)
    {
        Assert.False(AgentExecutionOptions.IsValidDockerInstanceId(value));
    }

    [Theory]
    [MemberData(nameof(ValidDockerDaemonIds))]
    public void DockerDaemonIdGrammar_AcceptsBoundedOpaqueIdentity(string? value)
    {
        Assert.True(AgentExecutionOptions.IsValidDockerDaemonId(value));
    }

    [Theory]
    [MemberData(nameof(InvalidDockerDaemonIds))]
    public void DockerDaemonIdGrammar_RejectsEmptyControlOrUnboundedIdentity(string? value)
    {
        Assert.False(AgentExecutionOptions.IsValidDockerDaemonId(value));
    }

    [Theory]
    [InlineData("tcp://docker.example.internal:2376", true)]
    [InlineData("tcp://localhost:1", true)]
    [InlineData("tcp://127.0.0.1:65535", true)]
    [InlineData("", false)]
    [InlineData("unix:///var/run/docker.sock", false)]
    [InlineData("tcp://Docker.example.internal:2376", false)]
    [InlineData("tcp://docker.example.internal:02376", false)]
    [InlineData("tcp://docker.example.internal:0", false)]
    [InlineData("tcp://docker.example.internal:65536", false)]
    [InlineData("tcp://user@docker.example.internal:2376", false)]
    [InlineData("tcp://docker.example.internal:2376/path", false)]
    [InlineData("tcp://[::1]:2376", false)]
    public void DockerHostGrammar_RequiresCanonicalLowerCaseTcpAuthority(string value, bool expected)
    {
        Assert.Equal(expected, AgentExecutionOptions.IsCanonicalDockerTcpHost(value));
    }

    [Theory]
    [InlineData("/usr/local/bin/docker", true)]
    [InlineData("/var/run/secrets/coding-agent/docker-client/ca.pem", true)]
    [InlineData("docker", false)]
    [InlineData("/", false)]
    [InlineData("/usr//local/bin/docker", false)]
    [InlineData("/usr/local/bin/docker/", false)]
    [InlineData("/usr/local/../bin/docker", false)]
    [InlineData(" /usr/local/bin/docker", false)]
    public void DockerClientPathGrammar_RequiresCanonicalAbsolutePath(string value, bool expected)
    {
        Assert.Equal(expected, AgentExecutionOptions.IsCanonicalAbsoluteDockerClientPath(value));
    }

    [Fact]
    public void DockerClientProfile_RequiresCanonicalExecutableAndAllowsCompleteExplicitConfigurationOnly()
    {
        var inherited = new AgentExecutionOptions { DockerExecutable = "/usr/local/bin/docker" };
        var explicitProfile = ValidExplicitDockerClientProfile();
        var partial = new AgentExecutionOptions
        {
            DockerExecutable = explicitProfile.DockerExecutable,
            DockerHost = explicitProfile.DockerHost,
            DockerTlsCaCertificatePath = explicitProfile.DockerTlsCaCertificatePath,
            DockerTlsClientCertificatePath = explicitProfile.DockerTlsClientCertificatePath,
            DockerCliConfigDirectory = explicitProfile.DockerCliConfigDirectory
        };

        Assert.True(inherited.HasValidDockerClientProfileConfiguration());
        Assert.False(inherited.HasValidExplicitDockerClientProfile());
        Assert.True(explicitProfile.HasValidDockerClientProfileConfiguration());
        Assert.True(explicitProfile.HasValidExplicitDockerClientProfile());
        Assert.False(partial.HasValidDockerClientProfileConfiguration());
        Assert.False(partial.HasValidExplicitDockerClientProfile());
    }

    private static AgentExecutionOptions ValidExplicitDockerClientProfile() => new()
    {
        DockerExecutable = "/usr/local/bin/docker",
        DockerHost = "tcp://docker.example.internal:2376",
        DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
        DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
        DockerTlsClientKeyPath = "/var/run/secrets/coding-agent/docker-client/key.pem",
        DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty"
    };

    [Theory]
    [InlineData("local", 1, 1, true)]
    [InlineData("local", 64, 2, true)]
    [InlineData("json-file", 2, 1, false)]
    [InlineData("LOCAL", 2, 1, false)]
    [InlineData("local", 0, 1, false)]
    [InlineData("local", 65, 1, false)]
    [InlineData("local", 2, 0, false)]
    [InlineData("local", 2, 3, false)]
    public void DockerLogPolicy_RequiresBoundedCanonicalLocalDriver(
        string driver,
        int maxSizeMegabytes,
        int maxFiles,
        bool expected)
    {
        Assert.Equal(
            expected,
            AgentExecutionOptions.IsValidDockerLogPolicy(driver, maxSizeMegabytes, maxFiles));
    }
}
