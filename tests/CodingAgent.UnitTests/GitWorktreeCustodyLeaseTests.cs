using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitWorktreeCustodyLeaseTests
{
    [Fact]
    public void CreateGuardProcessStartInfo_ClearEnvironmentRemovesInheritedValuesAndAppliesReviewedValues()
    {
        var inheritedName = $"CODING_AGENT_CUSTODY_INHERITED_{Guid.NewGuid():N}";
        var reviewedName = $"CODING_AGENT_CUSTODY_REVIEWED_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(inheritedName, "must-not-leak");
        try
        {
            var command = new ShellCommand(
                "git",
                ["status"],
                Path.GetTempPath(),
                EnvironmentVariables: new Dictionary<string, string?>
                {
                    [reviewedName] = "reviewed"
                },
                ClearInheritedEnvironment: true);

            var startInfo = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(command);

            Assert.False(startInfo.Environment.ContainsKey(inheritedName));
            Assert.Equal("reviewed", startInfo.Environment[reviewedName]);
            Assert.False(startInfo.UseShellExecute);
            Assert.True(startInfo.RedirectStandardInput);
            Assert.True(startInfo.RedirectStandardOutput);
            Assert.True(startInfo.RedirectStandardError);
        }
        finally
        {
            Environment.SetEnvironmentVariable(inheritedName, null);
        }
    }

    [Fact]
    public void CreateGuardProcessStartInfo_DefaultModePreservesInheritedEnvironment()
    {
        var inheritedName = $"CODING_AGENT_CUSTODY_INHERITED_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(inheritedName, "inherited");
        try
        {
            var command = new ShellCommand("git", ["status"], Path.GetTempPath());

            var startInfo = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(command);

            Assert.Equal("inherited", startInfo.Environment[inheritedName]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(inheritedName, null);
        }
    }
}
