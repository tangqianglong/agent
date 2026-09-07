using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DockerClientInvocationPolicyTests
{
    [Fact]
    public void CreateInvocation_RevalidatesExecutableIdentityAtEveryPointOfUse()
    {
        var options = ValidOptions();
        var provider = new FixedDockerExecutableIdentityProvider(
            DockerExecutableIdentityTestFixture.Create(options.DockerExecutable));
        var policy = new DockerClientInvocationPolicy(
            options,
            provider,
            new FixedDockerClientTlsMaterialIdentityProvider(options));

        var first = policy.CreateInvocation(["version"], Path.GetTempPath());
        var second = policy.CreateInvocation(["info"], Path.GetTempPath());

        Assert.Equal(2, provider.ResolveCalls);
        Assert.Equal(options.DockerExecutable, first.FileName);
        Assert.Equal(options.DockerExecutable, second.FileName);
    }

    [Fact]
    public void CreateInvocation_IdentityDriftAfterPriorSuccessFailsBeforeReturningInvocation()
    {
        var options = ValidOptions();
        var identity = DockerExecutableIdentityTestFixture.Create(options.DockerExecutable);
        var provider = new CallbackDockerExecutableIdentityProvider(call =>
            call == 1
                ? identity
                : throw new InvalidOperationException("Docker executable identity verification failed."));
        var policy = new DockerClientInvocationPolicy(
            options,
            provider,
            new FixedDockerClientTlsMaterialIdentityProvider(options));

        var first = policy.CreateInvocation(["version"], Path.GetTempPath());
        var error = Assert.Throws<InvalidOperationException>(() =>
            policy.CreateInvocation(["info"], Path.GetTempPath()));

        Assert.Equal(options.DockerExecutable, first.FileName);
        Assert.Equal(2, provider.ResolveCalls);
        Assert.Equal("Docker executable identity verification failed.", error.Message);
    }

    private static AgentExecutionOptions ValidOptions() => new()
    {
        Backend = "Docker",
        DockerExecutable = DockerExecutableIdentityTestFixture.CanonicalPath,
        DockerHost = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
        DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
        DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
        DockerTlsClientKeyPath = "/var/run/secrets/coding-agent/docker-client/key.pem",
        DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty"
    };
}
