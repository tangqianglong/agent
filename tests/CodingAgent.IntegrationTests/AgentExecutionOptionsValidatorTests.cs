using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class AgentExecutionOptionsValidatorTests
{
    [Theory]
    [InlineData("backend", "AgentExecution:Backend must be Host or Docker.")]
    [InlineData("host-paths", "AgentExecution:HostExecutablePaths must contain only canonical absolute executable paths")]
    [InlineData("docker-profile", "Docker execution requires either no explicit client profile settings")]
    [InlineData("instance-id", "Docker execution requires a stable lower-case AgentExecution:DockerInstanceId")]
    [InlineData("optional-daemon-id", "AgentExecution:DockerExpectedDaemonId must be an exact bounded Docker daemon identity")]
    [InlineData("probe-timeout", "AgentExecution:DockerProbeTimeoutSeconds must be between 1 and 60.")]
    [InlineData("image-reference", "AgentExecution:DockerImage must be a bounded ASCII Docker image reference")]
    [InlineData("pull-policy", "AgentExecution:PullPolicy must be exactly never, missing, or always.")]
    [InlineData("log-policy", "Docker execution requires AgentExecution:DockerLogDriver=local")]
    [InlineData("cpu", "AgentExecution:CpuLimit must be between 0 and 64.")]
    [InlineData("memory", "AgentExecution:MemoryLimitBytes must be between 128 MiB and 128 GiB.")]
    [InlineData("pids", "AgentExecution:PidsLimit must be between 16 and 4096.")]
    [InlineData("production-backend", "Production Worker requires AgentExecution:Backend=Docker.")]
    [InlineData("production-profile", "Production Worker requires a complete canonical explicit mTLS Docker client profile")]
    [InlineData("production-leaf-pin", "Production Worker requires AgentExecution:DockerExpectedServerLeafCertificateSha256")]
    [InlineData("production-spki-pin", "Production Worker requires AgentExecution:DockerExpectedServerPublicKeySpkiSha256")]
    [InlineData("production-git", "Production Worker requires AgentExecution:HostExecutablePaths:git")]
    [InlineData("production-daemon-id", "Production Worker requires AgentExecution:DockerExpectedDaemonId")]
    [InlineData("production-image", "Production Worker requires AgentExecution:DockerImage with an exact lowercase sha256 digest.")]
    [InlineData("production-read-only", "Production Worker requires a read-only sandbox root filesystem")]
    public void Validate_RejectsEveryContractBranch(string scenario, string expectedFailure)
    {
        var values = CreateValidProductionValues();

        switch (scenario)
        {
            case "backend":
                values["AgentExecution:Backend"] = "Podman";
                break;
            case "host-paths":
                values["AgentExecution:HostExecutablePaths:git"] = "git";
                break;
            case "docker-profile":
                values["AgentExecution:DockerTlsClientKeyPath"] = string.Empty;
                break;
            case "instance-id":
                values["AgentExecution:DockerInstanceId"] = "Invalid-Uppercase";
                break;
            case "optional-daemon-id":
                values["AgentExecution:DockerExpectedDaemonId"] = "daemon\nidentity";
                break;
            case "probe-timeout":
                values["AgentExecution:DockerProbeTimeoutSeconds"] = "0";
                break;
            case "image-reference":
                values["AgentExecution:DockerImage"] = "example.invalid/sandbox@sha256:" + new string('a', 63);
                break;
            case "pull-policy":
                values["AgentExecution:PullPolicy"] = "Never";
                break;
            case "log-policy":
                values["AgentExecution:DockerLogDriver"] = "json-file";
                break;
            case "cpu":
                values["AgentExecution:CpuLimit"] = "0";
                break;
            case "memory":
                values["AgentExecution:MemoryLimitBytes"] = "134217727";
                break;
            case "pids":
                values["AgentExecution:PidsLimit"] = "15";
                break;
            case "production-backend":
                values["AgentExecution:Backend"] = "Host";
                break;
            case "production-profile":
                values["AgentExecution:DockerHost"] = "http://docker.example:2376";
                break;
            case "production-leaf-pin":
                values["AgentExecution:DockerExpectedServerLeafCertificateSha256"] = new string('A', 64);
                break;
            case "production-spki-pin":
                values["AgentExecution:DockerExpectedServerPublicKeySpkiSha256"] = new string('B', 64);
                break;
            case "production-git":
                values["AgentExecution:HostExecutablePaths:git"] = "git";
                break;
            case "production-daemon-id":
                values["AgentExecution:DockerExpectedDaemonId"] = string.Empty;
                break;
            case "production-image":
                values["AgentExecution:DockerImage"] = "example.invalid/sandbox:stable";
                break;
            case "production-read-only":
                values["AgentExecution:ReadOnlyRootFileSystem"] = "false";
                break;
            default:
                throw new InvalidOperationException($"Unknown validation scenario: {scenario}");
        }

        var configuration = CreateConfiguration(values);
        var validator = new AgentExecutionOptionsValidator(
            configuration,
            runsWorker: true,
            isProduction: true);

        var result = validator.Validate(Options.DefaultName, BindOptions(configuration));

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, failure =>
            failure.Contains(expectedFailure, StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_AcceptsCompleteProductionWorkerContract()
    {
        var configuration = CreateConfiguration(CreateValidProductionValues());
        var validator = new AgentExecutionOptionsValidator(
            configuration,
            runsWorker: true,
            isProduction: true);

        var result = validator.Validate(Options.DefaultName, BindOptions(configuration));

        Assert.True(result.Succeeded);
    }
    [Fact]
    public void Validate_ValidatesNullAndDefaultNamesButSkipsOtherNamedOptions()
    {
        var values = CreateValidProductionValues();
        values["AgentExecution:CpuLimit"] = "0";
        var configuration = CreateConfiguration(values);
        var validator = new AgentExecutionOptionsValidator(
            configuration,
            runsWorker: true,
            isProduction: true);
        var options = BindOptions(configuration);

        var nullName = validator.Validate(null, options);
        var defaultName = validator.Validate(Options.DefaultName, options);
        var otherName = validator.Validate("other", options);

        Assert.True(nullName.Failed);
        Assert.True(defaultName.Failed);
        Assert.Equal(defaultName.Failures, nullName.Failures);
        Assert.True(otherName.Skipped);
    }

    [Fact]
    public void Validate_RejectsNullOptionsBeforeNamedOptionFiltering()
    {
        var validator = new AgentExecutionOptionsValidator(
            CreateConfiguration(new Dictionary<string, string?>()),
            runsWorker: false,
            isProduction: false);

        Assert.Throws<ArgumentNullException>(() => validator.Validate("other", null!));
    }

    [Fact]
    public void Validate_ApiOnlySkipsDockerOwnershipRulesButStillEnforcesResourceBounds()
    {
        var values = CreateValidProductionValues();
        values["AgentExecution:DockerExecutable"] = "docker";
        values["AgentExecution:DockerHost"] = "tcp://must-not-be-evaluated.example:2376";
        values["AgentExecution:DockerTlsCaCertificatePath"] = string.Empty;
        values["AgentExecution:DockerInstanceId"] = "Invalid-Uppercase";
        values["AgentExecution:DockerExpectedDaemonId"] = "daemon\nidentity";
        values["AgentExecution:DockerProbeTimeoutSeconds"] = "0";
        values["AgentExecution:DockerImage"] = "invalid image";
        values["AgentExecution:PullPolicy"] = "Never";
        values["AgentExecution:DockerLogDriver"] = "json-file";
        var configuration = CreateConfiguration(values);
        var validator = new AgentExecutionOptionsValidator(
            configuration,
            runsWorker: false,
            isProduction: true);

        var dockerRulesSkipped = validator.Validate(Options.DefaultName, BindOptions(configuration));
        values["AgentExecution:CpuLimit"] = "0";
        var invalidResourceConfiguration = CreateConfiguration(values);
        var invalidResourceValidator = new AgentExecutionOptionsValidator(
            invalidResourceConfiguration,
            runsWorker: false,
            isProduction: true);
        var resourceRuleEnforced = invalidResourceValidator.Validate(
            Options.DefaultName,
            BindOptions(invalidResourceConfiguration));

        Assert.True(dockerRulesSkipped.Succeeded);
        Assert.True(resourceRuleEnforced.Failed);
        Assert.Equal(
            ["AgentExecution:CpuLimit must be between 0 and 64."],
            resourceRuleEnforced.Failures);
    }

    [Fact]
    public void ValidateConfiguration_MatchesOptionsPipelineFailureOrderAndMetadata()
    {
        var values = CreateValidProductionValues();
        values["AgentExecution:HostExecutablePaths:git"] = "git";
        values["AgentExecution:DockerHost"] = "tcp://must-not-appear.example:2376";
        values["AgentExecution:DockerTlsClientKeyPath"] = string.Empty;
        values["AgentExecution:DockerInstanceId"] = "Invalid-Uppercase";
        values["AgentExecution:DockerExpectedDaemonId"] = "daemon\nidentity";
        values["AgentExecution:DockerProbeTimeoutSeconds"] = "0";
        values["AgentExecution:DockerImage"] = "example.invalid/sandbox@sha256:" + new string('a', 63);
        values["AgentExecution:PullPolicy"] = "Never";
        values["AgentExecution:DockerLogDriver"] = "json-file";
        values["AgentExecution:DockerLogMaxSizeMegabytes"] = "0";
        values["AgentExecution:DockerLogMaxFiles"] = "3";
        values["AgentExecution:CpuLimit"] = "0";
        values["AgentExecution:MemoryLimitBytes"] = "1";
        values["AgentExecution:PidsLimit"] = "1";
        values["AgentExecution:DockerExpectedServerLeafCertificateSha256"] = new string('A', 64);
        values["AgentExecution:DockerExpectedServerPublicKeySpkiSha256"] = new string('B', 64);
        values["AgentExecution:ReadOnlyRootFileSystem"] = "false";
        var configuration = CreateConfiguration(values);
        var validator = new AgentExecutionOptionsValidator(
            configuration,
            runsWorker: true,
            isProduction: true);

        var preflightException = Assert.Throws<OptionsValidationException>(
            validator.ValidateConfiguration);

        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<AgentExecutionOptions>>(validator);
        services.AddOptions<AgentExecutionOptions>()
            .Bind(configuration.GetSection(AgentExecutionOptions.SectionName));
        using var provider = services.BuildServiceProvider();
        var pipelineException = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<AgentExecutionOptions>>().Value);

        Assert.Equal(pipelineException.OptionsName, preflightException.OptionsName);
        Assert.Equal(pipelineException.OptionsType, preflightException.OptionsType);
        Assert.Equal(pipelineException.Failures, preflightException.Failures);
        Assert.Equal(
            [
                "AgentExecution:HostExecutablePaths must contain only canonical absolute executable paths keyed by logical executable name.",
                "Docker execution requires either no explicit client profile settings or one complete canonical AgentExecution Docker mTLS client profile.",
                "Docker execution requires a stable lower-case AgentExecution:DockerInstanceId shared by all Worker replicas in the deployment.",
                "AgentExecution:DockerExpectedDaemonId must be an exact bounded Docker daemon identity without control characters.",
                "AgentExecution:DockerProbeTimeoutSeconds must be between 1 and 60.",
                "AgentExecution:DockerImage must be a bounded ASCII Docker image reference; any digest must be one exact lowercase sha256 digest.",
                "AgentExecution:PullPolicy must be exactly never, missing, or always.",
                "Docker execution requires AgentExecution:DockerLogDriver=local, DockerLogMaxSizeMegabytes between 1 and 64, and DockerLogMaxFiles between 1 and 2.",
                "AgentExecution:CpuLimit must be between 0 and 64.",
                "AgentExecution:MemoryLimitBytes must be between 128 MiB and 128 GiB.",
                "AgentExecution:PidsLimit must be between 16 and 4096.",
                "Production Worker requires a complete canonical explicit mTLS Docker client profile, exact server certificate pins, and absolute Docker executable path.",
                "Production Worker requires AgentExecution:DockerExpectedServerLeafCertificateSha256 as an exact lowercase SHA-256 digest.",
                "Production Worker requires AgentExecution:DockerExpectedServerPublicKeySpkiSha256 as an exact lowercase SHA-256 digest.",
                "Production Worker requires AgentExecution:HostExecutablePaths:git to be a canonical absolute path to git.",
                "Production Worker requires AgentExecution:DockerExpectedDaemonId to pin the exact Docker daemon identity.",
                "Production Worker requires AgentExecution:DockerImage with an exact lowercase sha256 digest.",
                "Production Worker requires a read-only sandbox root filesystem and canonical PullPolicy=never."
            ],
            preflightException.Failures);
        Assert.DoesNotContain("must-not-appear", preflightException.ToString(), StringComparison.Ordinal);
    }
    [Fact]
    public void ValidateConfiguration_DoesNotExposeDockerEndpointValue()
    {
        const string secret = "must-not-appear-in-errors";
        var values = CreateValidProductionValues();
        values["AgentExecution:DockerHost"] = $"tcp://{secret}.example:2376";
        values["AgentExecution:DockerTlsClientKeyPath"] = string.Empty;
        var configuration = CreateConfiguration(values);
        var validator = new AgentExecutionOptionsValidator(
            configuration,
            runsWorker: true,
            isProduction: true);

        var exception = Assert.Throws<OptionsValidationException>(
            validator.ValidateConfiguration);

        Assert.Contains(
            "Docker execution requires either no explicit client profile settings",
            exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(secret, exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateForRegistration_PreservesInvalidOperationExceptionAndFirstFailure()
    {
        var values = CreateValidProductionValues();
        values["AgentExecution:Backend"] = "Podman";
        var configuration = CreateConfiguration(values);
        var validator = new AgentExecutionOptionsValidator(
            configuration,
            runsWorker: true,
            isProduction: false);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            validator.ValidateForRegistration(BindOptions(configuration)));

        Assert.Equal("AgentExecution:Backend must be Host or Docker.", exception.Message);
    }

    [Fact]
    public void ProductionComposition_UsesOneValidatorForPreflightAndOptionsPipeline()
    {
        var program = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Program.cs"));
        var blockStart = program.IndexOf(
            "var agentExecutionOptionsValidator = new AgentExecutionOptionsValidator(",
            StringComparison.Ordinal);
        var blockEnd = program.IndexOf(
            "var sourceMutationLockOptionsValidator = new SourceMutationLockOptionsValidator(",
            StringComparison.Ordinal);
        var hostBuild = program.IndexOf("var app = builder.Build();", StringComparison.Ordinal);

        Assert.True(blockStart >= 0, "AgentExecution validator construction was not found.");
        Assert.True(blockEnd > blockStart, "AgentExecution registration block was not found.");
        Assert.True(hostBuild > blockEnd, "AgentExecution preflight must run before root-provider build.");
        var block = program[blockStart..blockEnd];
        Assert.Contains(
            "builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<AgentExecutionOptions>>(",
            block,
            StringComparison.Ordinal);
        Assert.Contains("agentExecutionOptionsValidator);", block, StringComparison.Ordinal);
        Assert.Contains("builder.Services.AddOptions<AgentExecutionOptions>()", block, StringComparison.Ordinal);
        Assert.Contains(".ValidateOnStart();", block, StringComparison.Ordinal);
        Assert.Contains(
            "agentExecutionOptionsValidator.ValidateConfiguration();",
            block,
            StringComparison.Ordinal);
        Assert.DoesNotContain(".Validate(", block, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildServiceProvider", block, StringComparison.Ordinal);
    }

    [Fact]
    public void InfrastructureRegistration_DelegatesExecutionOnlyRulesToCentralValidator()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Infrastructure",
            "DependencyInjection",
            "ServiceCollectionExtensions.cs"));

        Assert.Contains("new AgentExecutionOptionsValidator(configuration, runsWorker, isProduction)", source,
            StringComparison.Ordinal);
        Assert.Contains(".ValidateForRegistration(executionOptions);", source, StringComparison.Ordinal);
        Assert.Contains("ValidateExecutionOutputCaptureContract(executionOptions, agentOptions, runsWorker);", source,
            StringComparison.Ordinal);
        Assert.DoesNotContain("ValidateExecutionOwnership", source, StringComparison.Ordinal);
        Assert.DoesNotContain("AgentExecution:Backend must be Host or Docker.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("AgentExecution:CpuLimit must be between 0 and 64.", source, StringComparison.Ordinal);
    }

    private static AgentExecutionOptions BindOptions(IConfiguration configuration)
    {
        var options = new AgentExecutionOptions();
        configuration.GetSection(AgentExecutionOptions.SectionName).Bind(options);
        return options;
    }

    private static IConfigurationRoot CreateConfiguration(
        IReadOnlyDictionary<string, string?> values) => new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    private static Dictionary<string, string?> CreateValidProductionValues() => new()
    {
        ["AgentExecution:Backend"] = "Docker",
        ["AgentExecution:HostExecutablePaths:git"] = CanonicalGitPath,
        ["AgentExecution:DockerExecutable"] = CanonicalDockerPath,
        ["AgentExecution:DockerHost"] = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
        ["AgentExecution:DockerTlsCaCertificatePath"] = "/var/run/secrets/coding-agent/docker-client/ca.pem",
        ["AgentExecution:DockerTlsClientCertificatePath"] = "/var/run/secrets/coding-agent/docker-client/cert.pem",
        ["AgentExecution:DockerTlsClientKeyPath"] = "/var/run/secrets/coding-agent/docker-client/key.pem",
        ["AgentExecution:DockerExpectedServerLeafCertificateSha256"] = new string('a', 64),
        ["AgentExecution:DockerExpectedServerPublicKeySpkiSha256"] = new string('b', 64),
        ["AgentExecution:DockerCliConfigDirectory"] = "/opt/coding-agent/docker-cli-empty",
        ["AgentExecution:DockerImage"] = "example.invalid/sandbox@sha256:" + new string('c', 64),
        ["AgentExecution:DockerInstanceId"] = "production-worker-tests",
        ["AgentExecution:DockerExpectedDaemonId"] = "production-daemon-tests",
        ["AgentExecution:DockerProbeTimeoutSeconds"] = "3",
        ["AgentExecution:PullPolicy"] = "never",
        ["AgentExecution:DockerLogDriver"] = "local",
        ["AgentExecution:DockerLogMaxSizeMegabytes"] = "2",
        ["AgentExecution:DockerLogMaxFiles"] = "1",
        ["AgentExecution:CpuLimit"] = "2",
        ["AgentExecution:MemoryLimitBytes"] = "2147483648",
        ["AgentExecution:PidsLimit"] = "256",
        ["AgentExecution:ReadOnlyRootFileSystem"] = "true"
    };

    private static string CanonicalGitPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Git\cmd\git.exe"
        : "/usr/bin/git";

    private static string CanonicalDockerPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Docker\docker.exe"
        : "/usr/bin/docker";

}
