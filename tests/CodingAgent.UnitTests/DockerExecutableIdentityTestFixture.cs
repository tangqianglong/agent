using System.Security.Cryptography;
using System.Text;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

internal static class DockerExecutableIdentityTestFixture
{
    public static string CanonicalPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Docker\docker.exe"
        : "/usr/local/bin/docker";

    public static DockerExecutableIdentity Create(
        string? path = null,
        string? pathSha256 = null,
        string? contentSha256 = null,
        long length = 12_345)
    {
        var resolvedPath = path ?? CanonicalPath;
        return new DockerExecutableIdentity(
            "docker",
            resolvedPath,
            pathSha256 ?? HashPath(resolvedPath),
            contentSha256 ?? new string('d', 64),
            length);
    }

    private static string HashPath(string path)
    {
        var digestInput = OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestInput))).ToLowerInvariant();
    }
}

internal sealed class FixedDockerExecutableIdentityProvider : IDockerExecutableIdentityProvider
{
    private readonly DockerExecutableIdentity _identity;
    private readonly Exception? _failure;

    public FixedDockerExecutableIdentityProvider(
        DockerExecutableIdentity? identity = null,
        Exception? failure = null)
    {
        _identity = identity ?? DockerExecutableIdentityTestFixture.Create();
        _failure = failure;
    }

    public int ResolveCalls { get; private set; }

    public DockerExecutableIdentity ResolveAndVerify()
    {
        ResolveCalls++;
        if (_failure is not null)
            throw _failure;
        return _identity;
    }
}
internal sealed class CallbackDockerExecutableIdentityProvider(
    Func<int, DockerExecutableIdentity> callback) : IDockerExecutableIdentityProvider
{
    private readonly Func<int, DockerExecutableIdentity> _callback = callback ??
        throw new ArgumentNullException(nameof(callback));

    public int ResolveCalls { get; private set; }

    public DockerExecutableIdentity ResolveAndVerify()
    {
        ResolveCalls++;
        return _callback(ResolveCalls);
    }
}

internal sealed class FixedDockerClientTlsMaterialIdentityProvider
    : IDockerClientTlsMaterialIdentityProvider
{
    private readonly DockerClientTlsMaterialSnapshot _snapshot;
    private readonly Exception? _failure;

    public FixedDockerClientTlsMaterialIdentityProvider(
        CodingAgent.Application.Configuration.AgentExecutionOptions options,
        DockerClientTlsMaterialIdentity? identity = null,
        Exception? failure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _snapshot = new DockerClientTlsMaterialSnapshot(
            identity ?? CreateIdentity(),
            options.DockerTlsCaCertificatePath,
            options.DockerTlsClientCertificatePath,
            options.DockerTlsClientKeyPath);
        _failure = failure;
    }

    public int ResolveIdentityCalls { get; private set; }
    public int ResolveSnapshotCalls { get; private set; }

    public DockerClientTlsMaterialIdentity ResolveAndVerify()
    {
        ResolveIdentityCalls++;
        ThrowIfConfigured();
        return _snapshot.Identity;
    }

    public DockerClientTlsMaterialSnapshot ResolveSnapshotAndVerify()
    {
        ResolveSnapshotCalls++;
        ThrowIfConfigured();
        return _snapshot;
    }

    private void ThrowIfConfigured()
    {
        if (_failure is not null)
            throw _failure;
    }

    private static DockerClientTlsMaterialIdentity CreateIdentity() => new(
        new string('a', 64),
        1,
        new string('b', 64),
        1,
        new string('c', 64),
        new string('d', 64));
}
