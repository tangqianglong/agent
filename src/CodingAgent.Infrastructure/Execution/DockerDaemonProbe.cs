using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Execution;

public enum DockerDaemonProbeStatus
{
    Verified,
    Unverified,
    IdentityMismatch,
    TlsPeerVerificationFailed,
    Unavailable,
    TimedOut,
    InvalidResponse,
    InvalidConfiguration,
    UnsupportedResourceLimits
}

/// <summary>
/// Deliberately excludes daemon IDs and CLI diagnostics so health responses cannot disclose them.
/// </summary>
public sealed record DockerDaemonProbeResult(DockerDaemonProbeStatus Status);

public interface IDockerDaemonProbe
{
    Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default);
}

public sealed class DockerDaemonProbe : IDockerDaemonProbe
{
    internal const int MaximumProbeOutputLength = 4096;
    internal static readonly IReadOnlyList<string> ProbeArguments =
        ["info", "--format", """{"ID":{{json .ID}},"MemoryLimit":{{json .MemoryLimit}},"SwapLimit":{{json .SwapLimit}},"CpuCfsPeriod":{{json .CPUCfsPeriod}},"CpuCfsQuota":{{json .CPUCfsQuota}},"PidsLimit":{{json .PidsLimit}}}"""];
    private static readonly string[] RequiredResourceCapabilities =
        ["MemoryLimit", "SwapLimit", "CpuCfsPeriod", "CpuCfsQuota", "PidsLimit"];

    private readonly AgentExecutionOptions _executionOptions;
    private readonly DockerClientInvocationPolicy _clientInvocationPolicy;
    private readonly IDockerDaemonTlsPeerIdentityProbe _tlsPeerIdentityProbe;
    private readonly IProcessRunner _processRunner;

    public DockerDaemonProbe(
        AgentExecutionOptions executionOptions,
        AgentOptions agentOptions,
        IDockerExecutableIdentityProvider dockerExecutableIdentityProvider)
        : this(
            executionOptions,
            new ProcessRunner(agentOptions),
            dockerExecutableIdentityProvider)
    { }

    internal DockerDaemonProbe(
        AgentExecutionOptions executionOptions,
        IProcessRunner processRunner,
        IDockerExecutableIdentityProvider? dockerExecutableIdentityProvider = null,
        IDockerClientTlsMaterialIdentityProvider? dockerClientTlsMaterialIdentityProvider = null,
        IDockerDaemonTlsPeerIdentityProbe? tlsPeerIdentityProbe = null)
    {
        _executionOptions = executionOptions ?? throw new ArgumentNullException(nameof(executionOptions));
        var tlsMaterialIdentityProvider = dockerClientTlsMaterialIdentityProvider ??
                                          new DockerClientTlsMaterialIdentityProvider(executionOptions);
        _clientInvocationPolicy = new DockerClientInvocationPolicy(
            executionOptions,
            dockerExecutableIdentityProvider ?? new DockerExecutableIdentityProvider(executionOptions),
            tlsMaterialIdentityProvider);
        _tlsPeerIdentityProbe = tlsPeerIdentityProbe ??
                                new DockerDaemonTlsPeerIdentityProbe(
                                    executionOptions,
                                    tlsMaterialIdentityProvider);
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public async Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_executionOptions.DockerProbeTimeoutSeconds is < 1 or > 60 ||
            !_clientInvocationPolicy.IsValidConfiguration)
        {
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.InvalidConfiguration);
        }
        if (!string.IsNullOrEmpty(_executionOptions.DockerExpectedDaemonId) &&
            !AgentExecutionOptions.IsValidDockerDaemonId(_executionOptions.DockerExpectedDaemonId))
        {
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.InvalidConfiguration);
        }

        if (_clientInvocationPolicy.UsesPinnedServerPeerIdentity)
        {
            var tlsPeerResult = await _tlsPeerIdentityProbe.ProbeAsync(cancellationToken)
                .ConfigureAwait(false);
            // A dependency can complete normally after its caller has cancelled.
            cancellationToken.ThrowIfCancellationRequested();
            var failure = tlsPeerResult.Status switch
            {
                DockerDaemonTlsPeerIdentityProbeStatus.Verified => (DockerDaemonProbeStatus?)null,
                DockerDaemonTlsPeerIdentityProbeStatus.VerificationFailed =>
                    DockerDaemonProbeStatus.TlsPeerVerificationFailed,
                DockerDaemonTlsPeerIdentityProbeStatus.TimedOut => DockerDaemonProbeStatus.TimedOut,
                DockerDaemonTlsPeerIdentityProbeStatus.InvalidConfiguration =>
                    DockerDaemonProbeStatus.InvalidConfiguration,
                _ => DockerDaemonProbeStatus.Unavailable
            };
            if (failure is DockerDaemonProbeStatus status)
                return new DockerDaemonProbeResult(status);
        }

        var workingDirectory = Path.GetTempPath();
        var logicalCommand = new ShellCommand(
            "docker",
            ProbeArguments,
            workingDirectory,
            TimeSpan.FromSeconds(_executionOptions.DockerProbeTimeoutSeconds));
        ProcessInvocation invocation;
        try
        {
            invocation = _clientInvocationPolicy.CreateInvocation(ProbeArguments, workingDirectory) with
            {
                RequireCompleteOutput = true,
                RequireUtf8Output = true
            };
        }
        catch (InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.InvalidConfiguration);
        }
        // Synchronous invocation identity checks can also outlast caller cancellation.
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _processRunner.RunAsync(
            invocation,
            logicalCommand,
            cleanup: null,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (result.Status == CommandExecutionStatus.Cancelled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.Unavailable);
        }
        if (result.Status == CommandExecutionStatus.TimedOut)
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.TimedOut);
        if (result.Status != CommandExecutionStatus.Succeeded || result.ExitCode != 0)
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.Unavailable);
        if (!string.IsNullOrEmpty(result.StandardError))
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.Unavailable);
        if (result.StandardOutput.Length > MaximumProbeOutputLength)
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.InvalidResponse);

        string? actualDaemonId;
        var supportsResourceLimits = true;
        try
        {
            using var document = JsonDocument.Parse(
                result.StandardOutput, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            // Exact shape plus every required property rejects duplicate, missing and unknown fields.
            // An ID-only response cannot establish that rootless or rootful cgroups enforce our flags.
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Count() != RequiredResourceCapabilities.Length + 1 ||
                !root.TryGetProperty("ID", out var identity) || identity.ValueKind != JsonValueKind.String)
                return new DockerDaemonProbeResult(DockerDaemonProbeStatus.InvalidResponse);
            actualDaemonId = identity.GetString();
            foreach (var name in RequiredResourceCapabilities)
            {
                if (!root.TryGetProperty(name, out var capability) ||
                    capability.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return new DockerDaemonProbeResult(DockerDaemonProbeStatus.InvalidResponse);
                supportsResourceLimits &= capability.GetBoolean();
            }
        }
        catch (JsonException)
        {
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.InvalidResponse);
        }

        if (!AgentExecutionOptions.IsValidDockerDaemonId(actualDaemonId))
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.InvalidResponse);
        if (!string.IsNullOrEmpty(_executionOptions.DockerExpectedDaemonId) &&
            !string.Equals(actualDaemonId, _executionOptions.DockerExpectedDaemonId, StringComparison.Ordinal))
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.IdentityMismatch);
        if (!supportsResourceLimits)
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.UnsupportedResourceLimits);
        if (string.IsNullOrEmpty(_executionOptions.DockerExpectedDaemonId))
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.Unverified);

        return new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified);
    }
}
