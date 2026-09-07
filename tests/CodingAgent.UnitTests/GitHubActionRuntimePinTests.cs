using System.Text.RegularExpressions;

namespace CodingAgent.UnitTests;

public sealed class GitHubActionRuntimePinTests
{
    // Reviewed official releases declare runs.using: node24; keep immutable identities.
    private const string CheckoutV701 = "3d3c42e5aac5ba805825da76410c181273ba90b1";
    private const string SetupDotnetV600 = "a98b56852c35b8e3190ac28c8c2271da59106c68";

    [Theory]
    [InlineData("attest-restricted-workspace-materialization-live-evidence.yml", 1, 0)]
    [InlineData("production-ci.yml", 4, 2)]
    [InlineData("publish-evaluation-fixture-registry.yml", 2, 2)]
    [InlineData("release-azure-key-vault-verifier-image.yml", 3, 0)]
    [InlineData("release-csi-probe-image.yml", 2, 0)]
    [InlineData("release-image.yml", 3, 2)]
    public void Workflow_UsesReviewedImmutableRuntimePinsWithoutUnsafeOptIns(
        string workflowName,
        int expectedCheckoutCount,
        int expectedSetupDotnetCount)
    {
        var workflow = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            ".github", "workflows", workflowName));
        var actions = Regex.Matches(
            workflow,
            @"(?m)^[ \t]*(?:-[ \t]+)?uses:[ \t]*actions/(?<action>checkout|setup-dotnet)@(?<pin>[^\s#]+)",
            RegexOptions.CultureInvariant).Cast<Match>().ToArray();

        Assert.Equal(expectedCheckoutCount, actions.Count(action => action.Groups["action"].Value == "checkout"));
        Assert.Equal(expectedSetupDotnetCount, actions.Count(action => action.Groups["action"].Value == "setup-dotnet"));
        Assert.All(actions, action =>
        {
            var expected = action.Groups["action"].Value == "checkout" ? CheckoutV701 : SetupDotnetV600;
            var pin = action.Groups["pin"].Value;
            Assert.Matches(@"\A[0-9a-f]{40}\z", pin);
            Assert.Equal(expected, pin);
        });
        Assert.DoesNotContain("allow-unsafe-pr-checkout:", workflow, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ACTIONS_ALLOW_USE_UNSECURE_NODE_VERSION", workflow, StringComparison.OrdinalIgnoreCase);
    }
}
