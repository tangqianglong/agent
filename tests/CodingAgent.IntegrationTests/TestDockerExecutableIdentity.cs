using System.Security.Cryptography;
using System.Text;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.IntegrationTests;

internal static class TestDockerExecutableIdentity
{
    public static string CanonicalPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Docker\docker.exe"
        : "/usr/local/bin/docker";

    public static DockerExecutableIdentity Create(string? path = null)
    {
        var resolvedPath = path ?? CanonicalPath;
        var digestInput = OperatingSystem.IsWindows()
            ? resolvedPath.ToLowerInvariant()
            : resolvedPath;
        var pathSha256 = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(digestInput))).ToLowerInvariant();
        return new DockerExecutableIdentity(
            "docker",
            resolvedPath,
            pathSha256,
            new string('d', 64),
            12_345);
    }
}

internal sealed class FixedDockerExecutableIdentityProvider(
    DockerExecutableIdentity? identity = null) : IDockerExecutableIdentityProvider
{
    private readonly DockerExecutableIdentity _identity = identity ?? TestDockerExecutableIdentity.Create();

    public DockerExecutableIdentity ResolveAndVerify() => _identity;
}

internal sealed class FixedDockerClientTlsMaterialIdentityProvider
    : IDockerClientTlsMaterialIdentityProvider
{
    private readonly DockerClientTlsMaterialSnapshot _snapshot;

    public FixedDockerClientTlsMaterialIdentityProvider(
        CodingAgent.Application.Configuration.AgentExecutionOptions options,
        DockerClientTlsMaterialIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _snapshot = new DockerClientTlsMaterialSnapshot(
            identity ?? new DockerClientTlsMaterialIdentity(
                new string('a', 64),
                1,
                new string('b', 64),
                1,
                new string('c', 64),
                new string('d', 64)),
            options.DockerTlsCaCertificatePath,
            options.DockerTlsClientCertificatePath,
            options.DockerTlsClientKeyPath);
    }

    public DockerClientTlsMaterialIdentity ResolveAndVerify() => _snapshot.Identity;

    public DockerClientTlsMaterialSnapshot ResolveSnapshotAndVerify() => _snapshot;
}
