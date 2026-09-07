using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelSelectorTests
{
    [Fact]
    public void Select_RejectsLegacyCodexAndUsesHighestRecommendedModel()
    {
        var selection = OpenAIModelSelector.Select(
            new OpenAIOptions { ModelId = "gpt-5.5", AutoSelectModel = true },
            ["gpt-5.5", "gpt-5.1-codex", "gpt-5.3-codex", "gpt-5.6-sol"]);

        Assert.Equal("gpt-5.6-sol", selection.ModelId);
        Assert.Equal("highest-version-gpt-model", selection.Reason);
    }

    [Fact]
    public void Select_NeverUsesAutoReviewAsDeveloperModel()
    {
        var selection = OpenAIModelSelector.Select(
            new OpenAIOptions { ModelId = "gpt-5.5", AutoSelectModel = true },
            ["codex-auto-review", "gpt-5.5"]);

        Assert.Equal("gpt-5.5", selection.ModelId);
        Assert.Equal("highest-version-gpt-model", selection.Reason);
    }

    [Fact]
    public void Select_UsesBestGeneralModelWhenOlderConfiguredModelExists()
    {
        var selection = OpenAIModelSelector.Select(
            new OpenAIOptions { ModelId = "gpt-5.4", AutoSelectModel = true },
            ["gpt-5.4", "gpt-5.6-sol"]);

        Assert.Equal("gpt-5.6-sol", selection.ModelId);
        Assert.Equal("highest-version-gpt-model", selection.Reason);
    }

    [Fact]
    public void Select_UsesBestGeneralGptWhenConfiguredModelIsUnavailable()
    {
        var selection = OpenAIModelSelector.Select(
            new OpenAIOptions { ModelId = "missing-model", AutoSelectModel = true },
            ["gpt-4o", "gpt-5.4-mini", "gpt-5.6-sol", "gpt-5.5"]);

        Assert.Equal("gpt-5.6-sol", selection.ModelId);
        Assert.Equal("highest-version-gpt-model", selection.Reason);
    }

    [Fact]
    public void Select_UsesEligibleExplicitPreferredCodingModelBeforeAutomaticRanking()
    {
        var selection = OpenAIModelSelector.Select(
            new OpenAIOptions
            {
                ModelId = "gpt-5.5",
                AutoSelectModel = true,
                PreferredCodingModels = ["gpt-5.5"]
            },
            ["gpt-5.3-codex", "gpt-5.5", "gpt-5.6-sol"]);

        Assert.Equal("gpt-5.5", selection.ModelId);
        Assert.Equal("preferred-coding-model", selection.Reason);
    }

    [Fact]
    public void Select_IgnoresExplicitPreferredCodingModelBelowMinimumVersion()
    {
        var selection = OpenAIModelSelector.Select(
            new OpenAIOptions
            {
                ModelId = "gpt-5.5",
                AutoSelectModel = true,
                PreferredCodingModels = ["gpt-5.3-codex"]
            },
            ["gpt-5.3-codex", "gpt-5.5"]);

        Assert.Equal("gpt-5.5", selection.ModelId);
        Assert.Equal("highest-version-gpt-model", selection.Reason);
    }
}
