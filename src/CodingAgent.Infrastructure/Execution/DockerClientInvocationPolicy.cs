using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Builds every Docker CLI process invocation from one immutable client-selection policy. Production
/// uses explicit global flags and an empty process environment so Docker context, config, proxy,
/// credential-helper, and endpoint variables inherited by the Worker cannot redirect the operation.
/// </summary>
internal sealed class DockerClientInvocationPolicy
{
    internal const int ExplicitGlobalArgumentCount = 11;

    private readonly AgentExecutionOptions _options;
    private readonly IDockerExecutableIdentityProvider _executableIdentityProvider;
    private readonly IDockerClientTlsMaterialIdentityProvider _tlsMaterialIdentityProvider;

    public DockerClientInvocationPolicy(
        AgentExecutionOptions options,
        IDockerExecutableIdentityProvider executableIdentityProvider,
        IDockerClientTlsMaterialIdentityProvider? tlsMaterialIdentityProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _executableIdentityProvider = executableIdentityProvider ??
                                      throw new ArgumentNullException(nameof(executableIdentityProvider));
        _tlsMaterialIdentityProvider = tlsMaterialIdentityProvider ??
                                       new DockerClientTlsMaterialIdentityProvider(options);
    }

    public bool IsValidConfiguration => _options.HasValidDockerClientProfileConfiguration();

    public bool UsesExplicitMutualTls => _options.HasValidExplicitDockerClientProfile();

    public bool UsesPinnedServerPeerIdentity =>
        UsesExplicitMutualTls && _options.HasValidDockerServerPeerPins();

    public ProcessInvocation CreateInvocation(
        IReadOnlyList<string> operationArguments,
        string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(operationArguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        if (!IsValidConfiguration)
            throw new InvalidOperationException("Docker client invocation profile is invalid.");

        var capturedOperationArguments =
            CommandArgumentPolicy.CaptureProcessTransportValid(
                operationArguments, nameof(operationArguments));

        DockerClientTlsMaterialSnapshot? tlsSnapshot = null;
        if (UsesExplicitMutualTls)
            tlsSnapshot = _tlsMaterialIdentityProvider.ResolveSnapshotAndVerify();

        var executable = _executableIdentityProvider.ResolveAndVerify();
        if (!UsesExplicitMutualTls)
        {
            return new ProcessInvocation(
                executable.Path,
                capturedOperationArguments,
                workingDirectory);
        }

        var arguments = new List<string>(capturedOperationArguments.Length + ExplicitGlobalArgumentCount)
        {
            "--config", _options.DockerCliConfigDirectory,
            "--host", _options.DockerHost,
            "--tlsverify",
            "--tlscacert", tlsSnapshot!.CaCertificatePath,
            "--tlscert", tlsSnapshot.ClientCertificatePath,
            "--tlskey", tlsSnapshot.ClientKeyPath
        };
        arguments.AddRange(capturedOperationArguments);
        CommandArgumentPolicy.EnsureProcessTransportValid(arguments, nameof(operationArguments));
        return new ProcessInvocation(
            executable.Path,
            arguments,
            workingDirectory,
            EnvironmentVariables: null,
            ClearEnvironment: true);
    }
}
