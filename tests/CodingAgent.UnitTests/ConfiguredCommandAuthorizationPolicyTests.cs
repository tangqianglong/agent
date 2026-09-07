using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;

namespace CodingAgent.UnitTests;

public sealed class ConfiguredCommandAuthorizationPolicyTests
{
    [Fact]
    public void DefaultPolicy_IsValidCanonicalProductionProfile()
    {
        var options = new AgentCommandAuthorizationOptions();

        Assert.True(AgentCommandAuthorizationPolicyContract.IsValid(options));
        Assert.True(AgentCommandAuthorizationPolicyContract.IsProductionWorkerPolicy(options));
    }

    [Fact]
    public void Contract_RejectsOverlappingVerbClassifications()
    {
        var options = new AgentCommandAuthorizationOptions();
        options.Rules["dotnet"].RequireApprovalVerbs = "test";

        Assert.False(AgentCommandAuthorizationPolicyContract.IsValid(options));
        Assert.False(AgentCommandAuthorizationPolicyContract.IsProductionWorkerPolicy(options));
    }

    [Fact]
    public void ProductionContract_RejectsUnclassifiedCanonicalVerbAndNonDenyFallback()
    {
        var missingVerb = new AgentCommandAuthorizationOptions();
        missingVerb.Rules["dotnet"].AllowVerbs = "restore,build,test,format,--info";

        var allowFallback = new AgentCommandAuthorizationOptions
        {
            DefaultDisposition = nameof(CommandAuthorizationDisposition.Allow)
        };

        Assert.True(AgentCommandAuthorizationPolicyContract.IsValid(missingVerb));
        Assert.False(AgentCommandAuthorizationPolicyContract.IsProductionWorkerPolicy(missingVerb));
        Assert.True(AgentCommandAuthorizationPolicyContract.IsValid(allowFallback));
        Assert.False(AgentCommandAuthorizationPolicyContract.IsProductionWorkerPolicy(allowFallback));
    }

    [Fact]
    public void Evaluate_UsesExactVerbClassificationAndDefaultDeny()
    {
        var options = new AgentCommandAuthorizationOptions();
        options.Rules["dotnet"].AllowVerbs = "restore,build,format,--info,--version";
        options.Rules["dotnet"].RequireApprovalVerbs = "test";
        var policy = new ConfiguredCommandAuthorizationPolicy(options);

        var allowed = policy.Evaluate(Command("dotnet", "build"));
        var approval = policy.Evaluate(Command("dotnet", "test"));
        var denied = policy.Evaluate(Command("dotnet", "publish"));
        var unknownExecutable = policy.Evaluate(Command("powershell", "test"));

        Assert.Equal(CommandAuthorizationDisposition.Allow, allowed.Disposition);
        Assert.Equal(ConfiguredCommandAuthorizationPolicy.AllowReasonCode, allowed.ReasonCode);
        Assert.Equal(CommandAuthorizationDisposition.RequireApproval, approval.Disposition);
        Assert.Equal(ConfiguredCommandAuthorizationPolicy.RequireApprovalReasonCode, approval.ReasonCode);
        Assert.Equal(CommandAuthorizationDisposition.Deny, denied.Disposition);
        Assert.Equal(ConfiguredCommandAuthorizationPolicy.FallbackDenyReasonCode, denied.ReasonCode);
        Assert.Equal(CommandAuthorizationDisposition.Deny, unknownExecutable.Disposition);
        Assert.Equal(policy.PolicySha256, allowed.PolicySha256);
        Assert.Equal(policy.PolicySha256, approval.PolicySha256);
        Assert.Equal(policy.PolicySha256, denied.PolicySha256);
        Assert.True(CommandPolicyEvaluationContract.IsCanonicalPolicySha256(policy.PolicySha256));
    }

    [Fact]
    public void PolicyIdentity_IsStableAcrossRuleAndVerbOrderingAndCase()
    {
        var first = new AgentCommandAuthorizationOptions();
        var second = new AgentCommandAuthorizationOptions
        {
            DefaultDisposition = "deny",
            Rules = new Dictionary<string, AgentCommandAuthorizationRuleOptions>(StringComparer.OrdinalIgnoreCase)
            {
                ["git"] = new()
                {
                    AllowVerbs = string.Join(',', AgentCommandCapabilityPolicyContract.GitAllowedVerbs.Reverse())
                },
                ["dotnet"] = new()
                {
                    AllowVerbs = "--VERSION,--INFO,FORMAT,TEST,BUILD,RESTORE"
                }
            }
        };

        var firstPolicy = new ConfiguredCommandAuthorizationPolicy(first);
        var secondPolicy = new ConfiguredCommandAuthorizationPolicy(second);

        Assert.Equal(firstPolicy.PolicySha256, secondPolicy.PolicySha256);
    }

    [Fact]
    public void PolicyIdentity_ChangesWhenOneDispositionChanges()
    {
        var allow = new AgentCommandAuthorizationOptions();
        var approval = new AgentCommandAuthorizationOptions();
        approval.Rules["dotnet"].AllowVerbs = "restore,build,format,--info,--version";
        approval.Rules["dotnet"].RequireApprovalVerbs = "test";

        Assert.NotEqual(
            new ConfiguredCommandAuthorizationPolicy(allow).PolicySha256,
            new ConfiguredCommandAuthorizationPolicy(approval).PolicySha256);
    }

    private static ShellCommand Command(string executable, string verb) =>
        new(executable, [verb], "C:\\workspace");
}
