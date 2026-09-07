using CodingAgent.Application.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace CodingAgent.Infrastructure.Configuration;

/// <summary>
/// Owns the execution-backend startup contract so registration, pre-provider startup preflight,
/// and the standard options pipeline enforce one ordered set of fail-closed rules.
/// </summary>
public sealed class AgentExecutionOptionsValidator(
    IConfiguration configuration,
    bool runsWorker,
    bool isProduction) : IValidateOptions<AgentExecutionOptions>
{
    public ValidateOptionsResult Validate(string? name, AgentExecutionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (name is not null && name != Options.DefaultName)
            return ValidateOptionsResult.Skip;

        var failures = new List<string>();
        var usesDocker = runsWorker &&
                         string.Equals(options.Backend, "Docker", StringComparison.OrdinalIgnoreCase);

        if (!string.Equals(options.Backend, "Host", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(options.Backend, "Docker", StringComparison.OrdinalIgnoreCase))
            failures.Add("AgentExecution:Backend must be Host or Docker.");
        if (!AgentExecutionOptions.IsValidHostExecutablePathConfiguration(options.HostExecutablePaths))
            failures.Add("AgentExecution:HostExecutablePaths must contain only canonical absolute executable paths keyed by logical executable name.");
        if (usesDocker && !options.HasValidDockerClientProfileConfiguration())
            failures.Add("Docker execution requires either no explicit client profile settings or one complete canonical AgentExecution Docker mTLS client profile.");
        if (usesDocker && !AgentExecutionOptions.IsValidDockerInstanceId(options.DockerInstanceId))
            failures.Add("Docker execution requires a stable lower-case AgentExecution:DockerInstanceId shared by all Worker replicas in the deployment.");
        if (usesDocker && !string.IsNullOrEmpty(options.DockerExpectedDaemonId) &&
            !AgentExecutionOptions.IsValidDockerDaemonId(options.DockerExpectedDaemonId))
            failures.Add("AgentExecution:DockerExpectedDaemonId must be an exact bounded Docker daemon identity without control characters.");
        if (usesDocker && options.DockerProbeTimeoutSeconds is < 1 or > 60)
            failures.Add("AgentExecution:DockerProbeTimeoutSeconds must be between 1 and 60.");
        if (usesDocker && !AgentExecutionOptions.IsValidDockerImageReference(options.DockerImage))
            failures.Add("AgentExecution:DockerImage must be a bounded ASCII Docker image reference; any digest must be one exact lowercase sha256 digest.");
        if (usesDocker && !AgentExecutionOptions.IsValidPullPolicy(options.PullPolicy))
            failures.Add("AgentExecution:PullPolicy must be exactly never, missing, or always.");
        if (usesDocker && !AgentExecutionOptions.IsValidDockerLogPolicy(
                options.DockerLogDriver,
                options.DockerLogMaxSizeMegabytes,
                options.DockerLogMaxFiles))
            failures.Add("Docker execution requires AgentExecution:DockerLogDriver=local, DockerLogMaxSizeMegabytes between 1 and 64, and DockerLogMaxFiles between 1 and 2.");
        if (options.CpuLimit is <= 0 or > 64)
            failures.Add("AgentExecution:CpuLimit must be between 0 and 64.");
        if (options.MemoryLimitBytes is < 134_217_728 or > 137_438_953_472)
            failures.Add("AgentExecution:MemoryLimitBytes must be between 128 MiB and 128 GiB.");
        if (options.PidsLimit is < 16 or > 4096)
            failures.Add("AgentExecution:PidsLimit must be between 16 and 4096.");
        if (runsWorker && isProduction &&
            !string.Equals(options.Backend, "Docker", StringComparison.OrdinalIgnoreCase))
            failures.Add("Production Worker requires AgentExecution:Backend=Docker.");
        if (runsWorker && isProduction && !options.HasValidPinnedExplicitDockerClientProfile())
            failures.Add("Production Worker requires a complete canonical explicit mTLS Docker client profile, exact server certificate pins, and absolute Docker executable path.");
        if (runsWorker && isProduction &&
            !AgentExecutionOptions.IsLowerSha256(options.DockerExpectedServerLeafCertificateSha256))
            failures.Add("Production Worker requires AgentExecution:DockerExpectedServerLeafCertificateSha256 as an exact lowercase SHA-256 digest.");
        if (runsWorker && isProduction &&
            !AgentExecutionOptions.IsLowerSha256(options.DockerExpectedServerPublicKeySpkiSha256))
            failures.Add("Production Worker requires AgentExecution:DockerExpectedServerPublicKeySpkiSha256 as an exact lowercase SHA-256 digest.");
        if (runsWorker && isProduction && !options.HasCanonicalHostExecutablePath("git"))
            failures.Add("Production Worker requires AgentExecution:HostExecutablePaths:git to be a canonical absolute path to git.");
        if (runsWorker && isProduction &&
            !AgentExecutionOptions.IsValidDockerDaemonId(options.DockerExpectedDaemonId))
            failures.Add("Production Worker requires AgentExecution:DockerExpectedDaemonId to pin the exact Docker daemon identity.");
        if (runsWorker && isProduction &&
            !AgentExecutionOptions.IsDigestPinnedDockerImage(options.DockerImage))
            failures.Add("Production Worker requires AgentExecution:DockerImage with an exact lowercase sha256 digest.");
        if (runsWorker && isProduction &&
            (!options.ReadOnlyRootFileSystem || options.PullPolicy != "never"))
            failures.Add("Production Worker requires a read-only sandbox root filesystem and canonical PullPolicy=never.");

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    public void ValidateConfiguration()
    {
        var options = new AgentExecutionOptions();
        configuration.GetSection(AgentExecutionOptions.SectionName).Bind(options);
        ThrowOptionsValidationExceptionIfFailed(options);
    }

    /// <summary>
    /// Preserves AddCodingAgent's fail-before-registration InvalidOperationException contract while
    /// delegating every execution-only rule to this validator.
    /// </summary>
    public void ValidateForRegistration(AgentExecutionOptions options)
    {
        var result = Validate(Options.DefaultName, options);
        if (result.Failed)
            throw new InvalidOperationException(result.Failures.First());
    }

    private void ThrowOptionsValidationExceptionIfFailed(AgentExecutionOptions options)
    {
        var result = Validate(Options.DefaultName, options);
        if (result.Failed)
        {
            throw new OptionsValidationException(
                Options.DefaultName,
                typeof(AgentExecutionOptions),
                result.Failures);
        }
    }
}
