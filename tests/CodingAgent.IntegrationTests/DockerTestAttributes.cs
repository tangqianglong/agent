using System.Text.RegularExpressions;
using CodingAgent.Application.Configuration;

namespace CodingAgent.IntegrationTests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class DockerConfiguredFactAttribute : FactAttribute
{
    public DockerConfiguredFactAttribute()
    {
        Skip = DockerTestEnvironment.GetSkipReason();
    }
}

internal static class DockerTestEnvironment
{
    internal const string MissingConfigurationReason =
        "Real Docker integration tests require CODING_AGENT_DOCKER_TEST_IMAGE, " +
        "CODING_AGENT_DOCKER_TEST_WORKSPACE, CODING_AGENT_DOCKER_TEST_INSTANCE_ID, and " +
        "CODING_AGENT_DOCKER_TEST_DAEMON_ID; the variables are not configured in this environment.";

    private const string RuntimeProbeFileName = "sandbox-runtime-probe.json";
    private static readonly Regex CanonicalImageId = new(
        "^sha256:[0-9a-f]{64}$",
        RegexOptions.CultureInvariant);

    public static string? GetSkipReason() =>
        GetSkipReason(
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_IMAGE"),
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_WORKSPACE"),
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_INSTANCE_ID"),
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_DAEMON_ID"),
            Environment.GetEnvironmentVariable("CODING_AGENT_REQUIRE_DOCKER_TESTS"));

    internal static string? GetSkipReason(
        string? image,
        string? workspace,
        string? instanceId,
        string? daemonId,
        string? requireDockerTests)
    {
        var required = ParseRequiredMode(requireDockerTests);
        if (!string.IsNullOrWhiteSpace(image) && !string.IsNullOrWhiteSpace(workspace) &&
            !string.IsNullOrWhiteSpace(instanceId) && !string.IsNullOrEmpty(daemonId)) return null;
        return required ? null : MissingConfigurationReason;
    }

    public static DockerTestConfiguration GetRequiredConfiguration() =>
        GetRequiredConfiguration(
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_IMAGE"),
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_WORKSPACE"),
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_INSTANCE_ID"),
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_DAEMON_ID"),
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_EXECUTABLE") ?? "docker",
            Environment.GetEnvironmentVariable("CODING_AGENT_REQUIRE_DOCKER_TESTS"),
            Environment.GetEnvironmentVariable("CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT"));

    internal static DockerTestConfiguration GetRequiredConfiguration(
        string? image,
        string? workspace,
        string? instanceId,
        string? daemonId,
        string? executable,
        string? requireDockerTests,
        string? runtimeProbeOutput)
    {
        var required = ParseRequiredMode(requireDockerTests);

        if (string.IsNullOrWhiteSpace(image) || string.IsNullOrWhiteSpace(workspace) ||
            string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrEmpty(daemonId))
        {
            throw new InvalidOperationException(
                "CODING_AGENT_DOCKER_TEST_IMAGE, CODING_AGENT_DOCKER_TEST_WORKSPACE, " +
                "CODING_AGENT_DOCKER_TEST_INSTANCE_ID, and CODING_AGENT_DOCKER_TEST_DAEMON_ID are required. " +
                "Mandatory Docker acceptance must fail closed rather than skip.");
        }

        if (!CanonicalImageId.IsMatch(image) && !AgentExecutionOptions.IsDigestPinnedDockerImage(image))
            throw new InvalidOperationException("CODING_AGENT_DOCKER_TEST_IMAGE must be pinned by sha256 digest.");
        if (!Path.IsPathFullyQualified(workspace))
            throw new InvalidOperationException("CODING_AGENT_DOCKER_TEST_WORKSPACE must be an absolute host path.");
        if (!AgentExecutionOptions.IsValidDockerInstanceId(instanceId))
            throw new InvalidOperationException(
                "CODING_AGENT_DOCKER_TEST_INSTANCE_ID must be a stable lower-case deployment identity.");
        if (!AgentExecutionOptions.IsValidDockerDaemonId(daemonId))
            throw new InvalidOperationException(
                "CODING_AGENT_DOCKER_TEST_DAEMON_ID must be the exact bounded Docker daemon identity without control characters.");
        if (string.IsNullOrWhiteSpace(executable) || executable.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidOperationException("CODING_AGENT_DOCKER_TEST_EXECUTABLE is invalid.");

        var normalizedRuntimeProbeOutput = NormalizeRuntimeProbeOutput(runtimeProbeOutput, required);
        return new DockerTestConfiguration(
            executable,
            image,
            Path.GetFullPath(workspace),
            instanceId,
            daemonId,
            normalizedRuntimeProbeOutput);
    }

    private static string? NormalizeRuntimeProbeOutput(string? value, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
            {
                throw new InvalidOperationException(
                    "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT is required for mandatory Docker acceptance.");
            }
            return null;
        }
        if (value.IndexOfAny(['\r', '\n', '\0']) >= 0 || !Path.IsPathFullyQualified(value))
        {
            throw new InvalidOperationException(
                "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT must be an absolute safe output path.");
        }

        var fullPath = Path.GetFullPath(value);
        if (!string.Equals(fullPath, value, StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(fullPath), RuntimeProbeFileName, StringComparison.Ordinal) ||
            Directory.Exists(fullPath))
        {
            throw new InvalidOperationException(
                "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT must be a canonical sandbox-runtime-probe.json path.");
        }
        return fullPath;
    }

    private static bool ParseRequiredMode(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Equals("false", StringComparison.OrdinalIgnoreCase))
            return false;
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
            return true;

        throw new InvalidOperationException(
            "CODING_AGENT_REQUIRE_DOCKER_TESTS must be exactly true or false when configured.");
    }
}

internal sealed record DockerTestConfiguration(
    string Executable,
    string Image,
    string WorkspaceRoot,
    string InstanceId,
    string DaemonId,
    string? RuntimeProbeOutput);
