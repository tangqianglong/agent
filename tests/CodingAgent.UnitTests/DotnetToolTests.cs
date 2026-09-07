using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DotnetToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-dotnet-tests", Guid.NewGuid().ToString("N"));

    public DotnetToolTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task BuildAsync_DefaultCommandIsSelfContained()
    {
        var shell = new RecordingShellTool(_ => new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            ExitCode = 0
        });
        var sut = new DotnetTool(shell);

        await sut.BuildAsync(_root, CancellationToken.None);

        var command = Assert.Single(shell.Commands);
        Assert.Equal(["build", "--nologo"], command.Arguments);
        Assert.DoesNotContain("--no-restore", command.Arguments);
    }

    [Fact]
    public async Task TestAsync_DefaultFallbackIsSelfContained()
    {
        var shell = new RecordingShellTool(_ => SuccessSummary(1));
        var sut = new DotnetTool(shell);

        var result = await sut.TestAsync(_root, CancellationToken.None);

        Assert.True(result.IsSuccess);
        var command = Assert.Single(shell.Commands);
        Assert.Equal(["test", "--nologo"], command.Arguments);
        Assert.DoesNotContain("--no-build", command.Arguments);
    }

    [Fact]
    public async Task TestAsync_DiscoversProjectWithoutTestInName_ByIsTestProject()
    {
        var project = CreateProject("Quality/Verification.csproj", "<IsTestProject>true</IsTestProject>");
        var shell = new RecordingShellTool(_ => SuccessSummary(3));
        var sut = new DotnetTool(shell);

        var result = await sut.TestAsync(_root, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.TotalTests);
        var command = Assert.Single(shell.Commands);
        Assert.Equal("test", command.Arguments[0]);
        Assert.Equal(Path.GetRelativePath(_root, project), command.Arguments[1]);
        Assert.Equal("--nologo", command.Arguments[2]);
        Assert.DoesNotContain("--no-build", command.Arguments);
    }

    [Fact]
    public async Task TestAsync_DiscoversMicrosoftTestSdkAndAggregatesMultipleProjects()
    {
        CreateProject("Checks/Alpha.csproj", "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.0\" />");
        CreateProject("Verification/Beta.csproj", "<IsTestProject>true</IsTestProject>");
        var call = 0;
        var shell = new RecordingShellTool(_ => SuccessSummary(++call));
        var sut = new DotnetTool(shell);

        var result = await sut.TestAsync(_root, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.TotalTests);
        Assert.Equal(3, result.PassedTests);
        Assert.Equal(2, shell.Commands.Count);
        Assert.All(shell.Commands, command =>
        {
            Assert.EndsWith(".csproj", command.Arguments[1], StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("--no-build", command.Arguments);
        });
    }

    [Fact]
    public async Task TestAsync_BoundsAggregateOutputUsingConstructionTimePolicy()
    {
        CreateProject("Checks/Alpha.csproj", "<IsTestProject>true</IsTestProject>");
        CreateProject("Checks/Beta.csproj", "<IsTestProject>true</IsTestProject>");
        var call = 0;
        var shell = new RecordingShellTool(_ =>
        {
            var result = SuccessSummary(++call);
            result.StandardOutput = new string((char)('A' + call), 64) + Environment.NewLine + result.StandardOutput;
            result.StandardError = new string((char)('a' + call), 64);
            return result;
        });
        var options = new AgentOptions { MaxCommandOutputLength = 80 };
        var sut = new DotnetTool(shell, options);
        options.MaxCommandOutputLength = 1_000;

        var result = await sut.TestAsync(_root, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.TotalTests);
        Assert.Equal(3, result.PassedTests);
        Assert.True(result.StandardOutput.Length <= 80);
        Assert.True(result.StandardError.Length <= 80);
        Assert.Contains("[truncated]", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("[truncated]", result.StandardError, StringComparison.Ordinal);
    }
    [Fact]
    public async Task TestAsync_DoesNotTreatSuccessfulProcessWithNoTestsAsSuccess()
    {
        CreateProject("Checks/Verification.csproj", "<IsTestProject>true</IsTestProject>");
        var shell = new RecordingShellTool(_ => new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = "test",
            ExitCode = 0,
            StandardOutput = "Build succeeded."
        });
        var sut = new DotnetTool(shell);

        var result = await sut.TestAsync(_root, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("未报告任何", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestAsync_BoundsSyntheticNoTestsDiagnostic()
    {
        CreateProject("Checks/Verification.csproj", "<IsTestProject>true</IsTestProject>");
        var shell = new RecordingShellTool(_ => new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = "test",
            ExitCode = 0,
            StandardOutput = "Build succeeded.",
            StandardError = new string('e', 80)
        });
        var sut = new DotnetTool(shell, new AgentOptions { MaxCommandOutputLength = 48 });

        var result = await sut.TestAsync(_root, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.StandardError.Length <= 48);
        Assert.Contains("[truncated]", result.StandardError, StringComparison.Ordinal);
    }
    [Fact]
    public async Task TestAsync_ParsesChineseSummary()
    {
        CreateProject("Checks/Verification.csproj", "<IsTestProject>true</IsTestProject>");
        var shell = new RecordingShellTool(_ => new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = "test",
            ExitCode = 0,
            StandardOutput = "已通过! - 失败: 0，通过: 7，已跳过: 1，总计: 8，持续时间: 1 s"
        });
        var sut = new DotnetTool(shell);

        var result = await sut.TestAsync(_root, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(8, result.TotalTests);
        Assert.Equal(7, result.PassedTests);
        Assert.Equal(1, result.SkippedTests);
    }

    [Fact]
    public async Task QualityConfiguration_RejectsPathEscapeAndArbitraryVerb()
    {
        var shell = new RecordingShellTool(_ => SuccessSummary(1));
        var sut = new DotnetTool(shell);
        await File.WriteAllTextAsync(Path.Combine(_root, "codingagent.json"), """{"test":["test","../outside.csproj"]}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.TestAsync(_root, CancellationToken.None));
        Assert.Empty(shell.Commands);

        await File.WriteAllTextAsync(Path.Combine(_root, "codingagent.json"), """{"build":["exec","evil"]}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.BuildAsync(_root, CancellationToken.None));
        Assert.Empty(shell.Commands);
    }

    [Fact]
    public async Task RequiredQualityGates_ExecuteConfiguredFormatAndLintInOrder()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "codingagent.json"),
            """{"format":["format","--verify-no-changes","--no-restore"],"lint":["format","analyzers","--verify-no-changes","--no-restore"],"requiredGates":["restore","build","test","format","lint"]}""");
        var shell = new RecordingShellTool(_ => new CommandResult
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            ExitCode = 0
        });
        var sut = new DotnetTool(shell);

        var results = await sut.RunConfiguredQualityGatesAsync(_root, CancellationToken.None);

        Assert.Equal(["format", "lint"], results.Keys);
        Assert.Equal(2, shell.Commands.Count);
        Assert.Equal(["format", "--verify-no-changes", "--no-restore"], shell.Commands[0].Arguments);
        Assert.Equal(["format", "analyzers", "--verify-no-changes", "--no-restore"], shell.Commands[1].Arguments);
    }

    [Theory]
    [InlineData("{\"requiredGates\":[\"publish\"]}")]
    [InlineData("{\"requiredGates\":[\"format\"]}")]
    [InlineData("{\"format\":[\"format\",\"--no-restore\"],\"requiredGates\":[\"format\"]}")]
    [InlineData("{\"lint\":[\"format\",\"--verify-no-changes\"],\"requiredGates\":[\"lint\"]}")]
    public async Task RequiredQualityGates_RejectUnsupportedMissingOrMutatingCommands(string json)
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "codingagent.json"), json);
        var shell = new RecordingShellTool(_ => new CommandResult { Status = CommandExecutionStatus.Succeeded });
        var sut = new DotnetTool(shell);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunConfiguredQualityGatesAsync(_root, CancellationToken.None));

        Assert.Empty(shell.Commands);
    }

    [Fact]
    public async Task QualityConfiguration_RejectsOptionPathEscape()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "codingagent.json"),
            """{"test":["test","--results-directory","../outside"]}""");
        var shell = new RecordingShellTool(_ => SuccessSummary(1));
        var sut = new DotnetTool(shell);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.TestAsync(_root, CancellationToken.None));

        Assert.Empty(shell.Commands);
    }

    [Fact]
    public async Task ConfiguredCommand_OversizedArgumentVectorFailsBeforeShellInvocation()
    {
        var configured = new List<string> { "test" };
        configured.AddRange(Enumerable.Repeat("--nologo", CommandArgumentPolicy.MaximumArgumentCount));
        await File.WriteAllTextAsync(
            Path.Combine(_root, "codingagent.json"),
            System.Text.Json.JsonSerializer.Serialize(new { test = configured }));
        var shell = new RecordingShellTool(_ => SuccessSummary(1));
        var sut = new DotnetTool(shell);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TestAsync(_root, CancellationToken.None));

        Assert.Contains("生产安全边界", error.Message, StringComparison.Ordinal);
        Assert.Empty(shell.Commands);
    }

    [Fact]
    public void ValidationSummary_RequiresAllConfiguredQualityGatesToPass()
    {
        var summary = new ValidationSummary
        {
            Restore = SuccessSummary(1),
            Build = SuccessSummary(1),
            Test = SuccessSummary(1),
            QualityGates = new Dictionary<string, CommandResult>(StringComparer.OrdinalIgnoreCase)
            {
                ["format"] = new() { Status = CommandExecutionStatus.Failed }
            }
        };

        Assert.False(summary.IsSuccessful);
        summary.QualityGates["format"].Status = CommandExecutionStatus.Succeeded;
        Assert.True(summary.IsSuccessful);
    }

    private string CreateProject(string relativePath, string marker)
    {
        var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{marker}</PropertyGroup></Project>");
        return path;
    }

    private static CommandResult SuccessSummary(int total) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        FileName = "dotnet",
        Arguments = "test",
        ExitCode = 0,
        StandardOutput = $"Passed! - Failed: 0, Passed: {total}, Skipped: 0, Total: {total}"
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class RecordingShellTool(Func<ShellCommand, CommandResult> result) : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(result(command));
        }
    }
}
