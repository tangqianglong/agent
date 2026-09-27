using CodingAgent.Api.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class WindowsOtlpTestTransportTests
{
    private const string Prefix = "OpenTelemetry:Otlp:";

    [Theory]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("whitespace")]
    [InlineData("relative")]
    [InlineData("missing-directory")]
    [InlineData("existing-file")]
    public void Configure_Options_InvalidScratchLeavesDestinationUnchanged(string scratchKind)
    {
        var options = CreateOptions();
        var scratchPath = GetInvalidScratch(scratchKind);

        AssertScratchResult(scratchKind, () => WindowsOtlpTestTransport.Configure(options, scratchPath!));

        Assert.Equal("original-node", options.WindowsTlsHelperNodePath);
        Assert.Equal("original-worker", options.WindowsTlsHelperScriptPath);
        Assert.Equal("original-scratch", options.WindowsTlsHelperScratchPath);
        Assert.Equal("https://original.invalid", options.Endpoint);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("whitespace")]
    [InlineData("relative")]
    [InlineData("missing-directory")]
    [InlineData("existing-file")]
    public void Configure_Settings_InvalidScratchLeavesDestinationUnchanged(string scratchKind)
    {
        var settings = CreateSettings();
        var before = settings.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        var scratchPath = GetInvalidScratch(scratchKind);

        AssertScratchResult(scratchKind, () => WindowsOtlpTestTransport.Configure(settings, scratchPath!));

        Assert.Equal(before, settings.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Configure_Options_ExistingScratchUsesReviewedBundleOnlyOnWindows()
    {
        var options = CreateOptions();
        var scratchPath = Path.GetTempPath();

        WindowsOtlpTestTransport.Configure(options, scratchPath);

        Assert.Equal(OperatingSystem.IsWindows() ? ReviewedNodePath() : "original-node", options.WindowsTlsHelperNodePath);
        Assert.Equal(OperatingSystem.IsWindows() ? ReviewedWorkerPath() : "original-worker", options.WindowsTlsHelperScriptPath);
        Assert.Equal(OperatingSystem.IsWindows() ? Path.GetFullPath(scratchPath) : "original-scratch", options.WindowsTlsHelperScratchPath);
        Assert.Equal("https://original.invalid", options.Endpoint);
    }

    [Fact]
    public void Configure_Settings_ExistingScratchPreservesUnrelatedSettings()
    {
        var settings = CreateSettings();
        var scratchPath = Path.GetTempPath();

        WindowsOtlpTestTransport.Configure(settings, scratchPath);

        Assert.Equal(4, settings.Count);
        Assert.Equal(OperatingSystem.IsWindows() ? ReviewedNodePath() : "original-node", settings[Prefix + "WindowsTlsHelperNodePath"]);
        Assert.Equal(OperatingSystem.IsWindows() ? ReviewedWorkerPath() : "original-worker", settings[Prefix + "WindowsTlsHelperScriptPath"]);
        Assert.Equal(OperatingSystem.IsWindows() ? Path.GetFullPath(scratchPath) : "original-scratch", settings[Prefix + "WindowsTlsHelperScratchPath"]);
        Assert.Equal("preserved", settings["Unrelated"]);
    }

    [Fact]
    public void Configure_NullOptionsIsRejected() =>
        Assert.Throws<ArgumentNullException>(() => WindowsOtlpTestTransport.Configure((AgentOtlpExporterOptions)null!, Path.GetTempPath()));

    [Fact]
    public void Configure_NullSettingsIsRejected() =>
        Assert.Throws<ArgumentNullException>(() => WindowsOtlpTestTransport.Configure((IDictionary<string, string?>)null!, Path.GetTempPath()));

    private static AgentOtlpExporterOptions CreateOptions() => new()
    {
        WindowsTlsHelperNodePath = "original-node",
        WindowsTlsHelperScriptPath = "original-worker",
        WindowsTlsHelperScratchPath = "original-scratch",
        Endpoint = "https://original.invalid"
    };

    private static Dictionary<string, string?> CreateSettings() => new(StringComparer.Ordinal)
    {
        [Prefix + "WindowsTlsHelperNodePath"] = "original-node",
        [Prefix + "WindowsTlsHelperScriptPath"] = "original-worker",
        [Prefix + "WindowsTlsHelperScratchPath"] = "original-scratch",
        ["Unrelated"] = "preserved"
    };

    private static string? GetInvalidScratch(string kind) => kind switch
    {
        "null" => null,
        "empty" => string.Empty,
        "whitespace" => " ",
        "relative" => "relative-scratch",
        "missing-directory" => MissingDirectoryPath(),
        "existing-file" => ReviewedWorkerPath(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string MissingDirectoryPath()
    {
        // Only name a missing path: this fixture creates no scratch directories or files.
        var path = Path.Combine(Path.GetTempPath(), $"otlp-validation-absent-{Guid.NewGuid():N}");
        Assert.False(Path.Exists(path));
        return path;
    }

    private static void AssertScratchResult(string kind, Action configure)
    {
        var exception = Record.Exception(configure);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(exception);
            return;
        }

        if (kind is "missing-directory" or "existing-file")
            Assert.IsType<DirectoryNotFoundException>(exception);
        else
            Assert.IsType<InvalidOperationException>(exception);
    }

    private static string ReviewedNodePath() => Path.GetFullPath(
        Environment.GetEnvironmentVariable("CODING_AGENT_TEST_WINDOWS_OTLP_NODE_PATH")
        ?? throw new InvalidOperationException("The reviewed Node test input is required on Windows."));

    private static string ReviewedWorkerPath() => RepositoryTestPaths.GetRepositoryFile(
        "src", "CodingAgent.Api", "OtlpTransport", "agent-otlp-node-worker.cjs");
}
