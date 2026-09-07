using CodingAgent.Application.Configuration;

namespace CodingAgent.UnitTests;

public sealed class AgentCommandCapabilityPolicyContractTests
{
    [Fact]
    public void Defaults_AreValidForDevelopmentButNotProductionWorker()
    {
        var options = new AgentSecurityOptions
        {
            AllowedWorkspaceRoots = [Directory.GetCurrentDirectory()],
            AllowedExecutables = ["dotnet", "git"]
        };

        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(options));
        Assert.False(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(options));
    }

    [Fact]
    public void CanonicalProductionWorkerPolicy_IsAccepted()
    {
        var options = CreateProductionPolicy();

        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(options));
        Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(options));
    }

    [Fact]
    public void ProductionWorkerPolicy_RejectsAdditionalVerb()
    {
        var options = CreateProductionPolicy();
        options.CommandCapabilities["dotnet"].AllowedVerbs += ",publish";

        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(options));
        Assert.False(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(options));
    }

    [Fact]
    public void ProductionWorkerPolicy_RejectsMissingDangerousArgumentDeny()
    {
        var options = CreateProductionPolicy();
        options.CommandCapabilities["git"].DeniedArgumentPrefixes = string.Join(',',
            AgentCommandCapabilityPolicyContract.ParseTokens(options.CommandCapabilities["git"].DeniedArgumentPrefixes)
                .Where(value => !value.Equals("--no-index", StringComparison.OrdinalIgnoreCase)));

        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(options));
        Assert.False(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(options));
    }

    [Fact]
    public void ProductionWorkerPolicy_RejectsUnreviewedGitEnvironmentProfile()
    {
        var options = CreateProductionPolicy();
        options.CommandCapabilities["git"].EnvironmentPolicy = AgentCommandEnvironmentPolicyIds.None;

        Assert.True(AgentCommandCapabilityPolicyContract.IsValid(options));
        Assert.False(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(options));
    }

    [Fact]
    public void PolicySchema_RejectsGitEnvironmentProfileForDotnet()
    {
        var options = CreateProductionPolicy();
        options.CommandCapabilities["dotnet"].EnvironmentPolicy =
            AgentCommandEnvironmentPolicyIds.GitHardenedV1;

        Assert.False(AgentCommandCapabilityPolicyContract.IsValid(options));
    }

    [Fact]
    public void PolicySchema_RejectsDuplicateCaseInsensitiveVerb()
    {
        var options = CreateProductionPolicy();
        options.CommandCapabilities["dotnet"].AllowedVerbs += ",BUILD";

        Assert.False(AgentCommandCapabilityPolicyContract.IsValid(options));
    }

    private static AgentSecurityOptions CreateProductionPolicy()
    {
        var options = new AgentSecurityOptions
        {
            AllowedWorkspaceRoots = [Directory.GetCurrentDirectory()],
            AllowedExecutables = ["dotnet", "git"]
        };
        options.CommandCapabilities["dotnet"].RequireIsolation = true;
        return options;
    }
}
