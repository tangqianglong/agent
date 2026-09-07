using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelRouterTests
{
    private static readonly string[] Models =
    [
        "codex-auto-review",
        "gpt-4o-mini",
        "gpt-5.1-codex",
        "gpt-5.3-codex",
        "gpt-5.5",
        "gpt-5.6-luna",
        "gpt-5.6-sol"
    ];

    [Fact]
    public void Route_SelectsGeneralReasoningModelForPlanner()
    {
        var route = Route(AgentModelPurpose.Planning);

        Assert.Equal("gpt-5.6-luna", route[0].ModelId);
        Assert.DoesNotContain(route, candidate => candidate.ModelId is "gpt-4o-mini" or "gpt-5.1-codex" or "gpt-5.3-codex");
        Assert.DoesNotContain("auto-review", route[0].ModelId, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Route_UsesOnlyVersion55OrHigherForDeveloper()
    {
        var route = Route(AgentModelPurpose.Coding);

        Assert.Equal("gpt-5.6-luna", route[0].ModelId);
        Assert.Equal(
            ["gpt-5.6-luna", "gpt-5.6-sol", "gpt-5.5"],
            route.Select(candidate => candidate.ModelId));
    }

    [Theory]
    [InlineData(AgentModelPurpose.PatchSelection)]
    [InlineData(AgentModelPurpose.Reviewing)]
    public void Route_AllowsSpecializedReviewModelOnlyForReviewWork(AgentModelPurpose purpose)
    {
        var route = Route(purpose);

        Assert.Equal("codex-auto-review", route[0].ModelId);
        Assert.DoesNotContain(route, candidate => candidate.ModelId is "gpt-4o-mini" or "gpt-5.1-codex" or "gpt-5.3-codex");
    }

    [Fact]
    public void Route_RespectsEligiblePurposeSpecificPreference()
    {
        var options = Options();
        options.PreferredPlanningModels = ["gpt-5.5"];

        var route = OpenAIModelRouter.Route(
            options,
            Models,
            new AgentModelRequest(AgentModelPurpose.Planning, 1000, "TaskPlan"));

        Assert.Equal("gpt-5.5", route[0].ModelId);
        Assert.Equal("preferred-planning-model", route[0].Reason);
    }

    [Fact]
    public void Route_IgnoresPurposeSpecificPreferenceBelowMinimumVersion()
    {
        var options = Options();
        options.PreferredCodingModels = ["gpt-5.3-codex"];

        var route = OpenAIModelRouter.Route(
            options,
            Models,
            new AgentModelRequest(AgentModelPurpose.Coding, 1000, "CodePatch"));

        Assert.Equal("gpt-5.6-luna", route[0].ModelId);
        Assert.DoesNotContain(route, candidate => candidate.ModelId == "gpt-5.3-codex");
    }

    [Fact]
    public void Route_UsesSemanticVersionComparisonForFutureModels()
    {
        var route = OpenAIModelRouter.Route(
            Options(),
            ["gpt-5.5", "gpt-5.6-sol", "gpt-5.10-codex"],
            new AgentModelRequest(AgentModelPurpose.Coding, 1000, "CodePatch"));

        Assert.Equal("gpt-5.10-codex", route[0].ModelId);
    }

    [Fact]
    public void Route_UsesOnlyConfiguredModelWhenAutonomousRoutingDisabled()
    {
        var options = Options();
        options.ModelId = "gpt-5.3-codex";
        options.AutonomousModelRouting = false;

        var route = OpenAIModelRouter.Route(
            options,
            Models,
            new AgentModelRequest(AgentModelPurpose.Coding, 1000, "CodePatch"));

        Assert.Single(route);
        Assert.Equal("gpt-5.3-codex", route[0].ModelId);
    }

    [Fact]
    public void Route_RejectsInvalidMinimumVersion()
    {
        var options = Options();
        options.MinimumAutonomousModelVersion = "latest";

        var exception = Assert.Throws<InvalidOperationException>(() => OpenAIModelRouter.Route(
            options,
            Models,
            new AgentModelRequest(AgentModelPurpose.Coding, 1000, "CodePatch")));

        Assert.Contains("MinimumAutonomousModelVersion", exception.Message, StringComparison.Ordinal);
    }

    private static IReadOnlyList<OpenAIModelRouter.Candidate> Route(AgentModelPurpose purpose) =>
        OpenAIModelRouter.Route(
            Options(),
            Models,
            new AgentModelRequest(purpose, 25_000, "TestResponse"));

    private static OpenAIOptions Options() => new()
    {
        ModelId = "gpt-5.5",
        AutoSelectModel = true,
        AutonomousModelRouting = true,
        MinimumAutonomousModelVersion = "5.5",
        AdditionalAutonomousModels = ["codex-auto-review"]
    };
}
