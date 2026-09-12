using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class CommandHardPolicyEvaluatorTests
{
    private static readonly string WorkingDirectory = Directory.GetCurrentDirectory();

    [Fact]
    public void Evaluate_AllowedCommandPassesWithNormalizedCommandAndStableContract()
    {
        var sut = CreateSut();
        var command = new ShellCommand(
            "DOTNET.EXE",
            ["build"],
            Path.Combine(WorkingDirectory, "."));

        var result = sut.Evaluate(command);

        Assert.Equal(CommandHardPolicyDisposition.Pass, result.Disposition);
        Assert.Equal(CommandHardPolicyContract.CurrentSchemaVersion, result.PolicySchemaVersion);
        Assert.Equal(CommandHardPolicyReasonCodes.Passed, result.ReasonCode);
        Assert.Null(result.SafeRejectionMessage);
        Assert.NotNull(result.NormalizedCommand);
        Assert.Equal("dotnet", result.NormalizedCommand.FileName);
        Assert.Equal(Path.GetFullPath(WorkingDirectory), result.NormalizedCommand.WorkingDirectory);
        Assert.Equal(command.Arguments, result.NormalizedCommand.Arguments);
        Assert.NotSame(command.Arguments, result.NormalizedCommand.Arguments);
        Assert.True(CommandPolicyEvaluationContract.IsCanonicalPolicySha256(result.PolicySha256));
        Assert.Equal(result.PolicySha256, CreateSut().Evaluate(command).PolicySha256);
    }

    [Fact]
    public void Evaluate_InvalidArgumentVectorIsDeniedWithoutEchoingArgumentContent()
    {
        var oversized = new string('s', CommandArgumentPolicy.MaximumArgumentCharacters + 1);
        var sut = CreateSut();

        var result = sut.Evaluate(
            new ShellCommand("dotnet", ["build", oversized], WorkingDirectory));

        AssertDenied(result, CommandHardPolicyReasonCodes.ArgumentsInvalid);
        Assert.DoesNotContain(oversized, result.SafeRejectionMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluate_ArgumentControlCharactersAreDeniedWithStableReason()
    {
        var sut = CreateSut();

        var result = sut.Evaluate(
            new ShellCommand("dotnet", ["build", "secret\nvalue"], WorkingDirectory));

        AssertDenied(result, CommandHardPolicyReasonCodes.ArgumentsContainControlCharacters);
        Assert.DoesNotContain("secret", result.SafeRejectionMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluate_PathQualifiedExecutableIsDeniedWithStableReason()
    {
        var sut = CreateSut();

        var result = sut.Evaluate(
            new ShellCommand(
                Path.Combine(WorkingDirectory, "dotnet"),
                ["build"],
                WorkingDirectory));

        AssertDenied(result, CommandHardPolicyReasonCodes.ExecutableNameRejected);
        Assert.DoesNotContain(WorkingDirectory, result.SafeRejectionMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Evaluate_UnapprovedVerbIsDeniedWithStableReason()
    {
        var sut = CreateSut();

        var result = sut.Evaluate(
            new ShellCommand("dotnet", ["publish"], WorkingDirectory));

        AssertDenied(result, CommandHardPolicyReasonCodes.CapabilityRejected);
    }

    [Fact]
    public void Evaluate_RequiredIsolationIsDeniedWhenBackendIsNotIsolated()
    {
        var security = CreateSecurity();
        security.CommandCapabilities["dotnet"].RequireIsolation = true;
        var sut = CreateSut(security, isolated: false);

        var result = sut.Evaluate(
            new ShellCommand("dotnet", ["build"], WorkingDirectory));

        AssertDenied(result, CommandHardPolicyReasonCodes.IsolationRequired);
    }

    [Fact]
    public void Evaluate_DeniedArgumentPrefixIsDeniedWithStableReason()
    {
        var sut = CreateSut();

        var result = sut.Evaluate(
            new ShellCommand(
                "dotnet",
                ["restore", "--source=https://example.invalid/index.json"],
                WorkingDirectory));

        AssertDenied(result, CommandHardPolicyReasonCodes.ArgumentRejected);
    }

    [Fact]
    public void Evaluate_UnapprovedEnvironmentIsDeniedWithoutEchoingNameOrValue()
    {
        const string secretName = "PRODUCTION_SECRET_TOKEN";
        const string secretValue = "do-not-disclose-value";
        var sut = CreateSut();
        var baseline = sut.Evaluate(new ShellCommand("dotnet", ["build"], WorkingDirectory));

        var result = sut.Evaluate(
            new ShellCommand(
                "dotnet",
                ["build"],
                WorkingDirectory,
                EnvironmentVariables: new Dictionary<string, string?>
                {
                    [secretName] = secretValue
                }));

        AssertDenied(result, CommandHardPolicyReasonCodes.EnvironmentRejected);
        Assert.Equal(baseline.PolicySha256, result.PolicySha256);
        Assert.DoesNotContain(secretName, result.SafeRejectionMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(secretValue, result.SafeRejectionMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(secretName, result.ReasonCode, StringComparison.Ordinal);
        Assert.DoesNotContain(secretValue, result.ReasonCode, StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluate_ArgumentPathOutsideWorkspaceIsDeniedWithoutEchoingPath()
    {
        var outsidePath = $"..{Path.DirectorySeparatorChar}outside-secret.csproj";
        var sut = CreateSut();

        var result = sut.Evaluate(
            new ShellCommand("dotnet", ["test", outsidePath], WorkingDirectory));

        AssertDenied(result, CommandHardPolicyReasonCodes.ArgumentPathRejected);
        Assert.DoesNotContain(outsidePath, result.SafeRejectionMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluate_WorkingDirectoryOutsideWorkspaceIsDeniedWithoutEchoingPath()
    {
        var outside = GetOutsideWorkspace();
        var sut = CreateSut();

        var result = sut.Evaluate(
            new ShellCommand("dotnet", ["build"], outside));

        AssertDenied(result, CommandHardPolicyReasonCodes.WorkingDirectoryRejected);
        Assert.DoesNotContain(outside, result.SafeRejectionMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Evaluate_PolicyDigestChangesWithEffectiveCapabilityOrBackendPolicy()
    {
        var baseline = CreateSut().Evaluate(
            new ShellCommand("dotnet", ["build"], WorkingDirectory));
        var changedSecurity = CreateSecurity();
        changedSecurity.CommandCapabilities["dotnet"].DeniedArgumentPrefixes += ",--changed-policy";
        var changedCapability = CreateSut(changedSecurity).Evaluate(
            new ShellCommand("dotnet", ["build"], WorkingDirectory));
        var changedBackend = CreateSut(isolated: false).Evaluate(
            new ShellCommand("dotnet", ["build"], WorkingDirectory));

        Assert.NotEqual(baseline.PolicySha256, changedCapability.PolicySha256);
        Assert.NotEqual(baseline.PolicySha256, changedBackend.PolicySha256);
        Assert.True(CommandPolicyEvaluationContract.IsCanonicalPolicySha256(baseline.PolicySha256));
    }

    [Fact]
    public void Evaluate_PolicyDigestCanonicalizesEquivalentPolicyOrderAndCase()
    {
        var secondaryRoot = Path.GetFullPath(Path.GetTempPath());
        var first = CreateSecurity();
        first.AllowedWorkspaceRoots = [WorkingDirectory, secondaryRoot];
        first.AllowedExecutables = ["dotnet", "git"];

        var defaults = AgentCommandCapabilityPolicyContract.CreateDefaultCapabilities();
        var second = new AgentSecurityOptions
        {
            AllowedWorkspaceRoots =
            [
                Path.Combine(secondaryRoot, "."),
                Path.Combine(WorkingDirectory, ".")
            ],
            AllowedExecutables = ["GIT", "DOTNET"],
            CommandCapabilities = new Dictionary<string, AgentCommandCapabilityOptions>(
                StringComparer.OrdinalIgnoreCase)
            {
                ["git"] = ReorderedCapability(defaults["git"]),
                ["dotnet"] = ReorderedCapability(defaults["dotnet"])
            }
        };

        var firstDigest = CreateSut(first, backendName: " ISOLATION-TEST ").Evaluate(
            new ShellCommand("dotnet", ["build"], WorkingDirectory)).PolicySha256;
        var secondDigest = CreateSut(second, backendName: "isolation-test").Evaluate(
            new ShellCommand("dotnet", ["BUILD"], WorkingDirectory)).PolicySha256;

        Assert.Equal(firstDigest, secondDigest);
        Assert.True(CommandPolicyEvaluationContract.IsCanonicalPolicySha256(firstDigest));
    }

    [Fact]
    public void PolicyEvaluationContractRequiresBoundedCanonicalReasonCodes()
    {
        Assert.True(CommandPolicyEvaluationContract.IsCanonicalReasonCode(
            CommandHardPolicyReasonCodes.Passed));
        Assert.False(CommandPolicyEvaluationContract.IsCanonicalReasonCode("Command-policy-invalid"));
        Assert.False(CommandPolicyEvaluationContract.IsCanonicalReasonCode("command_policy_invalid"));
        Assert.False(CommandPolicyEvaluationContract.IsCanonicalReasonCode("command--policy-invalid"));
        Assert.False(CommandPolicyEvaluationContract.IsCanonicalReasonCode("-command-policy-invalid"));
        Assert.False(CommandPolicyEvaluationContract.IsCanonicalReasonCode("command-policy-invalid-"));
        Assert.False(CommandPolicyEvaluationContract.IsCanonicalReasonCode(
            new string('a', CommandPolicyEvaluationContract.MaximumReasonCodeCharacters + 1)));
    }

    [Fact]
    public void DefaultAuthorizationPolicyAllowsReviewedVerbsAndDeniesUnknownCommands()
    {
        var policy = new ConfiguredCommandAuthorizationPolicy(new AgentCommandAuthorizationOptions());

        var allowed = policy.Evaluate(new ShellCommand("dotnet", ["build"], WorkingDirectory));
        var denied = policy.Evaluate(new ShellCommand("powershell", ["invoke"], WorkingDirectory));

        Assert.Equal(CommandAuthorizationDisposition.Allow, allowed.Disposition);
        Assert.Equal(CommandAuthorizationDisposition.Deny, denied.Disposition);
        Assert.Equal(CommandAuthorizationPolicyContract.CurrentSchemaVersion, allowed.PolicySchemaVersion);
        Assert.Equal(policy.PolicySha256, allowed.PolicySha256);
        Assert.Equal(policy.PolicySha256, denied.PolicySha256);
        Assert.True(CommandPolicyEvaluationContract.IsCanonicalPolicySha256(policy.PolicySha256));
        Assert.True(Enum.IsDefined(CommandAuthorizationDisposition.RequireApproval));
    }

    private static CommandHardPolicyEvaluator CreateSut(
        AgentSecurityOptions? security = null,
        bool isolated = true,
        string backendName = "isolation-test")
    {
        security ??= CreateSecurity();
        return new CommandHardPolicyEvaluator(
            security,
            new IsolationBackend(isolated, backendName),
            new ProjectPathValidator(security));
    }

    private static AgentCommandCapabilityOptions ReorderedCapability(
        AgentCommandCapabilityOptions source) => new()
        {
            AllowedVerbs = string.Join(',', AgentCommandCapabilityPolicyContract.ParseTokens(source.AllowedVerbs)
            .Reverse()
            .Select(value => value.ToUpperInvariant())),
            RequireIsolation = source.RequireIsolation,
            RequireWorkspaceContainment = source.RequireWorkspaceContainment,
            EnvironmentPolicy = source.EnvironmentPolicy,
            DeniedArgumentPrefixes = string.Join(',',
            AgentCommandCapabilityPolicyContract.ParseTokens(source.DeniedArgumentPrefixes)
                .Reverse()
                .Select(value => value.ToUpperInvariant()))
        };

    private static AgentSecurityOptions CreateSecurity() => new()
    {
        AllowedWorkspaceRoots = [WorkingDirectory],
        AllowedExecutables = ["dotnet"]
    };

    private static string GetOutsideWorkspace()
    {
        var outside = Path.GetFullPath(Path.GetTempPath());
        if (outside.Equals(WorkingDirectory, StringComparison.OrdinalIgnoreCase) ||
            outside.StartsWith(WorkingDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            outside = Directory.GetParent(WorkingDirectory)?.FullName ?? Path.GetPathRoot(WorkingDirectory)!;
        }

        return outside;
    }

    private static void AssertDenied(
        CommandHardPolicyEvaluation result,
        string expectedReasonCode)
    {
        Assert.Equal(CommandHardPolicyDisposition.Deny, result.Disposition);
        Assert.Equal(CommandHardPolicyContract.CurrentSchemaVersion, result.PolicySchemaVersion);
        Assert.Equal(expectedReasonCode, result.ReasonCode);
        Assert.Null(result.NormalizedCommand);
        Assert.False(string.IsNullOrWhiteSpace(result.SafeRejectionMessage));
    }

    private sealed class IsolationBackend(bool isolated, string name) : ICommandExecutionBackend
    {
        public string Name => name;

        public bool IsIsolated(string executable) => isolated;

        public Task<CommandResult> ExecuteAsync(
            ShellCommand command,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Evaluation tests must not dispatch commands.");
    }
}
