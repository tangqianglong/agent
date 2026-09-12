using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogRouting_ActualDiscoveryAndDurableReplayShareAdmittedPolicy(bool nullLists)
    {
        var control = CatalogRouting_Fixture(gated: false);
        using var controlHandler = control.Handler;
        using var controlCatalog = control.Catalog;
        using var controlProvider = control.Provider;
        Assert.Equal("ok", (await CompleteAsync(control.Fixture).WaitAsync(TimeSpan.FromSeconds(5))).Value);
        var expectedCatalog = await control.Catalog.GetModelsAsync(default);

        var current = CatalogRouting_Fixture(gated: true);
        using var handler = current.Handler;
        using var catalog = current.Catalog;
        using var provider = current.Provider;
        var pending = CompleteAsync(current.Fixture);
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var options = current.Fixture.Options;
            if (nullLists)
            {
                // Keep routing enabled: disabled routing would hide the catalog's null-list read.
                options.PreferredPlanningModels = null!;
                options.PreferredCodingModels = null!;
                options.PreferredReviewModels = null!;
                options.AdditionalAutonomousModels = null!;
            }
            else
            {
                options.ModelId = "gpt-5.6";
                options.AutoSelectModel = false;
                options.AutonomousModelRouting = false;
                options.MinimumAutonomousModelVersion = "5.6";
                options.PreferredPlanningModels[0] = "gpt-5.6";
                options.PreferredCodingModels[0] = "gpt-5.6";
                options.PreferredReviewModels[0] = "gpt-5.6";
                options.AdditionalAutonomousModels[0] = "custom-beta";
            }
        }
        finally { handler.Release.TrySetResult(); }

        Assert.Equal("ok", (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Value);
        // The provider already froze routing in round670; verifying only the dispatched model
        // would miss the real catalog publishing a different configured/default/role policy.
        var observedCatalog = await catalog.GetModelsAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        OpenAIModelCatalogRoutingSnapshotTests.AssertSamePolicy(expectedCatalog, observedCatalog);
        var expected = control.Fixture.Store.Current;
        var observed = current.Fixture.Store.Current;
        Assert.Equal("gpt-5.5", observed.RouteModelId);
        Assert.Equal(expected.RouteModelId, observed.RouteModelId);
        Assert.Equal(expected.RouteFingerprint, observed.RouteFingerprint);
        Assert.Equal(expected.InputHash, observed.InputHash);
        Assert.Equal(expected.OperationId, observed.OperationId);
        Assert.Equal(LlmOperationStatus.Verified, observed.Status);
        Assert.Equal(1, current.Fixture.Store.AuthorizeCalls);
        Assert.Equal("gpt-5.5", Assert.Single(current.Factory.Models));
        Assert.Equal("ok", (await CompleteAsync(current.Fixture).WaitAsync(TimeSpan.FromSeconds(5))).Value);
        Assert.Same(observedCatalog, await catalog.GetModelsAsync(default));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, current.Fixture.Chat.CallCount);
        Assert.Single(current.Factory.Models);
    }

    private static (Fixture Fixture, AgentChatCompletionProvider Provider,
        OpenAIModelCatalogService Catalog, OpenAIModelCatalogRoutingSnapshotTests.GatedHandler Handler,
        AgentModelRoutingSnapshotTests.RecordingFactory Factory) CatalogRouting_Fixture(bool gated)
    {
        var fixture = CreateFixture(new InMemoryLlmOperationStore(), ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"));
        fixture = fixture with { Options = OpenAIModelCatalogRoutingSnapshotTests.Options() };
        var handler = new OpenAIModelCatalogRoutingSnapshotTests.GatedHandler(gated);
        var catalog = OpenAIModelCatalogRoutingSnapshotTests.Catalog(fixture.Options, handler);
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory(fixture.Chat);
        var provider = OpenAIModelCatalogRoutingSnapshotTests.Provider(fixture.Options, catalog, factory);
        return (fixture with { Client = RoutingSnapshot_Client(fixture, provider) }, provider, catalog, handler, factory);
    }
}
