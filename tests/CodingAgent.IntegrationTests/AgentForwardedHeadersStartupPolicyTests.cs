using CodingAgent.Api.Configuration;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class AgentForwardedHeadersStartupPolicyTests
{
    public static TheoryData<string, string> AmbientEnablementCases => new()
    {
        { "ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true" },
        { "DOTNET_FORWARDEDHEADERS_ENABLED", "TRUE" },
        { "ForwardedHeaders_Enabled", "TrUe" },
    };

    [Theory]
    [MemberData(nameof(AmbientEnablementCases))]
    public void EnvironmentPolicy_RejectsEveryFrameworkEnablementAlias(
        string enabledVariable,
        string enabledValue)
    {
        string? ReadVariable(string name) =>
            string.Equals(name, enabledVariable, StringComparison.Ordinal) ? enabledValue : null;

        var exception = Assert.Throws<InvalidOperationException>(() =>
            AgentForwardedHeadersStartupPolicy.RejectAmbientEnvironmentEnablement(ReadVariable));

        Assert.Equal(AgentForwardedHeadersStartupPolicy.RejectionMessage, exception.Message);
        Assert.DoesNotContain(enabledVariable, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(enabledValue, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("1")]
    [InlineData(" true ")]
    public void EnvironmentPolicy_PreservesFrameworkDisabledSemantics(string? value)
    {
        AgentForwardedHeadersStartupPolicy.RejectAmbientEnvironmentEnablement(_ => value);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("TrUe")]
    public void ConfigurationPolicy_RejectsFrameworkEnablement(string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [AgentForwardedHeadersStartupPolicy.FrameworkConfigurationKey] = value,
            })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            AgentForwardedHeadersStartupPolicy.RejectAmbientConfigurationEnablement(configuration));

        Assert.Equal(AgentForwardedHeadersStartupPolicy.RejectionMessage, exception.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("1")]
    [InlineData(" true ")]
    public void ConfigurationPolicy_PreservesFrameworkDisabledSemantics(string? value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [AgentForwardedHeadersStartupPolicy.FrameworkConfigurationKey] = value,
            })
            .Build();

        AgentForwardedHeadersStartupPolicy.RejectAmbientConfigurationEnablement(configuration);
    }

    [Fact]
    public void ConfigurationPolicy_RejectsNullConfiguration()
    {
        Assert.Throws<ArgumentNullException>(() =>
            AgentForwardedHeadersStartupPolicy.RejectAmbientConfigurationEnablement(null!));
    }
}
