namespace CodingAgent.IntegrationTests;

public sealed class DockerTestAttributesTests
{
    private static string RuntimeProbeOutput =>
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sandbox-runtime-probe.json"));

    [Theory]
    [InlineData(null, null, null, null, null, true)]
    [InlineData("", "/tmp/docker-tests", "docker-acceptance", "daemon-id", "false", true)]
    [InlineData("image@sha256:abc", "   ", "docker-acceptance", "daemon-id", "false", true)]
    [InlineData("image@sha256:abc", "/tmp/docker-tests", "", "daemon-id", "false", true)]
    [InlineData("image@sha256:abc", "/tmp/docker-tests", "docker-acceptance", "", "false", true)]
    [InlineData(null, null, null, null, "true", false)]
    [InlineData(null, null, null, null, "TRUE", false)]
    [InlineData("image@sha256:abc", "/tmp/docker-tests", "docker-acceptance", "daemon-id", null, false)]
    public void SkipContract_IsExplicitAndRequiredModeFailsClosed(
        string? image,
        string? workspace,
        string? instanceId,
        string? daemonId,
        string? requireDockerTests,
        bool expectedSkip)
    {
        var reason = DockerTestEnvironment.GetSkipReason(
            image,
            workspace,
            instanceId,
            daemonId,
            requireDockerTests);

        Assert.Equal(expectedSkip, reason is not null);
        if (expectedSkip)
            Assert.Equal(DockerTestEnvironment.MissingConfigurationReason, reason);
    }

    [Theory]
    [InlineData("sha256:")]
    [InlineData("example.invalid/team/sandbox:release@sha256:")]
    public void RequiredConfiguration_AcceptsCanonicalImageIdOrRepositoryDigest(string prefix)
    {
        var image = prefix + new string('a', 64);

        var configuration = DockerTestEnvironment.GetRequiredConfiguration(
            image,
            Path.GetTempPath(),
            "docker-acceptance",
            "daemon-id",
            "docker",
            "true",
            RuntimeProbeOutput);

        Assert.Equal(image, configuration.Image);
        Assert.Equal(RuntimeProbeOutput, configuration.RuntimeProbeOutput);
    }

    [Fact]
    public void RequiredConfiguration_AllowsMissingRuntimeProbeOutputOutsideMandatoryMode()
    {
        var configuration = DockerTestEnvironment.GetRequiredConfiguration(
            "sha256:" + new string('a', 64),
            Path.GetTempPath(),
            "docker-acceptance",
            "daemon-id",
            "docker",
            "false",
            null);

        Assert.Null(configuration.RuntimeProbeOutput);
    }

    [Fact]
    public void RequiredConfiguration_RequiresRuntimeProbeOutputInMandatoryMode()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            DockerTestEnvironment.GetRequiredConfiguration(
                "sha256:" + new string('a', 64),
                Path.GetTempPath(),
                "docker-acceptance",
                "daemon-id",
                "docker",
                "true",
                null));

        Assert.Contains("CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sandbox-runtime-probe.json")]
    [InlineData("wrong-name.json")]
    [InlineData("line\nbreak/sandbox-runtime-probe.json")]
    public void RequiredConfiguration_RejectsUnsafeRuntimeProbeOutput(string output)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            DockerTestEnvironment.GetRequiredConfiguration(
                "sha256:" + new string('a', 64),
                Path.GetTempPath(),
                "docker-acceptance",
                "daemon-id",
                "docker",
                "true",
                output));

        Assert.Contains("CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sha256:", 'A')]
    [InlineData("example.invalid/team/sandbox@sha256:", 'A')]
    [InlineData("sha256:", 'g')]
    [InlineData("example.invalid/team/sandbox@sha256:", 'g')]
    [InlineData("example.invalid/team/sandbox @sha256:", 'a')]
    [InlineData("example.invalid/team/sandbox@bad@sha256:", 'a')]
    public void RequiredConfiguration_RejectsNonCanonicalImageDigest(string prefix, char digestCharacter)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            DockerTestEnvironment.GetRequiredConfiguration(
                prefix + new string(digestCharacter, 64),
                Path.GetTempPath(),
                "docker-acceptance",
                "daemon-id",
                "docker",
                "true",
                RuntimeProbeOutput));

        Assert.Contains("CODING_AGENT_DOCKER_TEST_IMAGE", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Controller-A")]
    [InlineData("-controller-a")]
    [InlineData("controller-a-")]
    [InlineData("controller a")]
    [InlineData("controller/a")]
    [InlineData("controller:a")]
    public void RequiredConfiguration_RejectsInvalidInstanceIdBeforeDockerIsInvoked(string instanceId)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            DockerTestEnvironment.GetRequiredConfiguration(
                "example.invalid/sandbox@sha256:" + new string('a', 64),
                Path.GetTempPath(),
                instanceId,
                "daemon-id",
                "executable-that-must-not-be-invoked",
                "true",
                RuntimeProbeOutput));

        Assert.Contains("CODING_AGENT_DOCKER_TEST_INSTANCE_ID", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredConfiguration_RejectsOverlongInstanceIdBeforeDockerIsInvoked()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            DockerTestEnvironment.GetRequiredConfiguration(
                "example.invalid/sandbox@sha256:" + new string('a', 64),
                Path.GetTempPath(),
                new string('a', 64),
                "daemon-id",
                "executable-that-must-not-be-invoked",
                "true",
                RuntimeProbeOutput));

        Assert.Contains("CODING_AGENT_DOCKER_TEST_INSTANCE_ID", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("line\nbreak")]
    [InlineData("line\rbreak")]
    public void RequiredConfiguration_RejectsInvalidDaemonIdBeforeDockerIsInvoked(string daemonId)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            DockerTestEnvironment.GetRequiredConfiguration(
                "example.invalid/sandbox@sha256:" + new string('a', 64),
                Path.GetTempPath(),
                "docker-acceptance",
                daemonId,
                "executable-that-must-not-be-invoked",
                "true",
                RuntimeProbeOutput));

        Assert.Contains("CODING_AGENT_DOCKER_TEST_DAEMON_ID", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("treu")]
    [InlineData(" true ")]
    public void SkipContract_RejectsAmbiguousRequiredMode(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            DockerTestEnvironment.GetSkipReason(null, null, null, null, value));

        Assert.Contains("exactly true or false", error.Message, StringComparison.Ordinal);
    }
}
