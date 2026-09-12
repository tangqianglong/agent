using CodingAgent.Application.Configuration;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    [Theory]
    [InlineData(nameof(OpenAIOptions.ModelId), false)]
    [InlineData(nameof(OpenAIOptions.AutoSelectModel), false)]
    [InlineData(nameof(OpenAIOptions.AutonomousModelRouting), false)]
    [InlineData(nameof(OpenAIOptions.MinimumAutonomousModelVersion), false)]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels), false)]
    [InlineData(nameof(OpenAIOptions.AdditionalAutonomousModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels), true)]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels), true)]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels), true)]
    [InlineData(nameof(OpenAIOptions.AdditionalAutonomousModels), true)]
    public async Task RoutingSnapshot_DurableIdentityUsesAdmittedPolicy(string property, bool replaceWithNull)
    {
        var control = RoutingSnapshot_Fixture(gated: false);
        using var controlProvider = control.Provider;
        Assert.Equal("ok", (await CompleteAsync(control.Fixture)).Value);
        var current = RoutingSnapshot_Fixture(gated: true);
        using var provider = current.Provider;
        var pending = CompleteAsync(current.Fixture);
        try
        {
            await current.Catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (replaceWithNull)
            {
                switch (property)
                {
                    case nameof(OpenAIOptions.PreferredPlanningModels): current.Fixture.Options.PreferredPlanningModels = null!; break;
                    case nameof(OpenAIOptions.PreferredCodingModels): current.Fixture.Options.PreferredCodingModels = null!; break;
                    case nameof(OpenAIOptions.PreferredReviewModels): current.Fixture.Options.PreferredReviewModels = null!; break;
                    default: current.Fixture.Options.AdditionalAutonomousModels = null!; break;
                }
            }
            else AgentModelRoutingSnapshotTests.Mutate(current.Fixture.Options, property);
        }
        finally { current.Catalog.Release.TrySetResult(); }

        Assert.Equal("ok", (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Value);
        var expected = control.Fixture.Store.Current;
        var observed = current.Fixture.Store.Current;
        Assert.Equal("gpt-5.6", observed.RouteModelId);
        Assert.Equal(expected.RouteModelId, observed.RouteModelId);
        Assert.Equal(expected.RouteFingerprint, observed.RouteFingerprint);
        Assert.Equal(expected.InputHash, observed.InputHash);
        Assert.Equal(expected.OperationId, observed.OperationId);
        Assert.Equal(LlmOperationStatus.Verified, observed.Status);
        Assert.Equal(1, current.Fixture.Store.AuthorizeCalls);
        Assert.Equal("gpt-5.6", Assert.Single(current.Factory.Models));
        Assert.Equal("ok", (await CompleteAsync(current.Fixture)).Value);
        Assert.Equal(1, current.Catalog.Calls);
        Assert.Equal(1, current.Fixture.Chat.CallCount);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.ModelId))]
    [InlineData(nameof(OpenAIOptions.AutoSelectModel))]
    [InlineData(nameof(OpenAIOptions.AutonomousModelRouting))]
    [InlineData(nameof(OpenAIOptions.MinimumAutonomousModelVersion))]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels))]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels))]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels))]
    [InlineData(nameof(OpenAIOptions.AdditionalAutonomousModels))]
    public void RoutingSnapshot_ConstructionRejectsProviderPolicyDrift(string property)
    {
        var fixture = RoutingSnapshot_BaseFixture();
        var catalog = new AgentModelRoutingSnapshotTests.GatedCatalog([], gated: false);
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory(fixture.Chat);
        using var provider = AgentModelRoutingSnapshotTests.Provider(fixture.Options, catalog, factory);
        AgentModelRoutingSnapshotTests.Mutate(fixture.Options, property);

        var failure = Assert.Throws<InvalidOperationException>(() => RoutingSnapshot_Client(fixture, provider));
        Assert.Contains("routing", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, catalog.Calls);
        Assert.Empty(factory.Models);
        Assert.Equal(0, fixture.Store.AuthorizeCalls);
        Assert.Equal(0, fixture.Chat.CallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoutingSnapshot_BindingComparesRawPolicyValuesNotNormalizedSets(bool reorder)
    {
        var fixture = RoutingSnapshot_BaseFixture();
        fixture.Options.PreferredPlanningModels = ["gpt-5.5", "gpt-5.6"];
        var catalog = new AgentModelRoutingSnapshotTests.GatedCatalog([], gated: false);
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory(fixture.Chat);
        using var provider = AgentModelRoutingSnapshotTests.Provider(fixture.Options, catalog, factory);
        fixture.Options.PreferredPlanningModels = reorder ? ["gpt-5.6", "gpt-5.5"] : [" GPT-5.5 ", "gpt-5.6"];
        Assert.Throws<InvalidOperationException>(() => RoutingSnapshot_Client(fixture, provider));
        Assert.Equal(0, catalog.Calls);
        Assert.Empty(factory.Models);
    }

    [Fact]
    public async Task RoutingSnapshot_EquivalentDetachedPolicyAcceptedAndFingerprintV1Unchanged()
    {
        var fixture = RoutingSnapshot_BaseFixture();
        fixture.Options.PreferredPlanningModels = [" GPT-5.5 ", "gpt-5.6"];
        fixture.Options.AdditionalAutonomousModels = ["custom-alpha", "CUSTOM-alpha"];
        var catalog = new AgentModelRoutingSnapshotTests.GatedCatalog(["gpt-5.5", "gpt-5.6"], gated: false);
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory(fixture.Chat);
        using var provider = AgentModelRoutingSnapshotTests.Provider(fixture.Options, catalog, factory);
        var detached = RoutingSnapshot_BaseFixture().Options;
        detached.PreferredPlanningModels = [" GPT-5.5 ", "gpt-5.6"];
        detached.AdditionalAutonomousModels = ["custom-alpha", "CUSTOM-alpha"];
        fixture = fixture with { Options = detached };
        fixture = fixture with { Client = RoutingSnapshot_Client(fixture, provider) };
        Assert.Equal("ok", (await CompleteAsync(fixture)).Value);
        var expected = Hash(CanonicalJsonV1.Serialize(new
        {
            Version = "llm-route/v1",
            Purpose = AgentModelPurpose.Planning.ToString(),
            ResponseType = typeof(TestReply).FullName!,
            ModelId = "gpt-5.6",
            SelectionReason = "preferred-planning-model",
            AutoSelectModel = true,
            AutonomousModelRouting = true,
            MinimumAutonomousModelVersion = "5.6",
            PreferredPlanningModels = new[] { " GPT-5.5 ", "gpt-5.6" },
            PreferredCodingModels = new[] { "gpt-5.5" },
            PreferredReviewModels = new[] { "gpt-5.5" },
            AdditionalAutonomousModels = new[] { "custom-alpha", "CUSTOM-alpha" }
        }));
        Assert.Equal(expected, fixture.Store.Current.RouteFingerprint);
        Assert.Equal(new[] { " GPT-5.5 ", "gpt-5.6" }, detached.PreferredPlanningModels);
        Assert.Equal(new[] { "custom-alpha", "CUSTOM-alpha" }, detached.AdditionalAutonomousModels);
    }

    [Fact]
    public async Task RoutingSnapshot_LegacyCustomProviderStillSupportedAndEvidenceFrozenBeforeCallback()
    {
        var fixture = RoutingSnapshot_BaseFixture();
        var control = fixture with { Client = RoutingSnapshot_Client(fixture, fixture.Provider) };
        Assert.Equal("ok", (await CompleteAsync(control)).Value);
        var current = RoutingSnapshot_BaseFixture();
        var provider = new RoutingSnapshot_CallbackProvider(current.Provider, () =>
        {
            current.Options.PreferredPlanningModels[0] = "gpt-5.6";
            current.Options.AdditionalAutonomousModels = null!;
        });
        current = current with { Client = RoutingSnapshot_Client(current, provider) };
        Assert.Equal("ok", (await CompleteAsync(current)).Value);
        Assert.Equal(control.Store.Current.RouteFingerprint, current.Store.Current.RouteFingerprint);
        Assert.Equal(control.Store.Current.InputHash, current.Store.Current.InputHash);
        Assert.Equal(control.Store.Current.OperationId, current.Store.Current.OperationId);
    }

    private static Fixture RoutingSnapshot_BaseFixture()
    {
        var fixture = CreateFixture(new InMemoryLlmOperationStore(), ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"));
        var options = AgentModelRoutingSnapshotTests.Options();
        options.MinimumAutonomousModelVersion = "5.6";
        return fixture with { Options = options };
    }

    private static (Fixture Fixture, AgentChatCompletionProvider Provider,
        AgentModelRoutingSnapshotTests.GatedCatalog Catalog, AgentModelRoutingSnapshotTests.RecordingFactory Factory)
        RoutingSnapshot_Fixture(bool gated)
    {
        var fixture = RoutingSnapshot_BaseFixture();
        var catalog = new AgentModelRoutingSnapshotTests.GatedCatalog(["gpt-5.5", "gpt-5.6"], gated: gated);
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory(fixture.Chat);
        var provider = AgentModelRoutingSnapshotTests.Provider(fixture.Options, catalog, factory);
        return (fixture with { Client = RoutingSnapshot_Client(fixture, provider) }, provider, catalog, factory);
    }

    private static SemanticKernelJsonClient RoutingSnapshot_Client(Fixture fixture, IAgentChatCompletionProvider provider) =>
        new(provider, fixture.Options, fixture.Endpoint, fixture.Transport,
            new AgentOptions { MaxConcurrentLlmCalls = 8 }, new RecordingExecutionBudget(),
            fixture.Store, fixture.LeaseAccessor, NoopLlmDurabilityCheckpoint.Instance,
            NullLogger<SemanticKernelJsonClient>.Instance, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));

    private sealed class RoutingSnapshot_CallbackProvider(IAgentChatCompletionProvider inner, Action onIdentity)
        : IAgentChatCompletionProvider
    {
        public string EndpointFingerprint { get { onIdentity(); return inner.EndpointFingerprint; } }
        public string TransportFingerprint => inner.TransportFingerprint;
        public Task<AgentChatCompletionContext> GetAsync(AgentModelRequest request,
            IReadOnlyCollection<string> excludedModelIds, CancellationToken cancellationToken) =>
            inner.GetAsync(request, excludedModelIds, cancellationToken);
        public Task<AgentChatCompletionContext> GetPinnedAsync(string modelId, string selectionReason,
            CancellationToken cancellationToken) => inner.GetPinnedAsync(modelId, selectionReason, cancellationToken);
    }
}
