using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogRoutingSnapshotTests
{
    [Theory]
    [InlineData(nameof(OpenAIOptions.ModelId), false)]
    [InlineData(nameof(OpenAIOptions.ModelId), true)]
    [InlineData(nameof(OpenAIOptions.AutoSelectModel), false)]
    [InlineData(nameof(OpenAIOptions.AutoSelectModel), true)]
    [InlineData(nameof(OpenAIOptions.AutonomousModelRouting), false)]
    [InlineData(nameof(OpenAIOptions.AutonomousModelRouting), true)]
    [InlineData(nameof(OpenAIOptions.MinimumAutonomousModelVersion), false)]
    [InlineData(nameof(OpenAIOptions.MinimumAutonomousModelVersion), true)]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels), true)]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels), true)]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels), true)]
    [InlineData(nameof(OpenAIOptions.AdditionalAutonomousModels), false)]
    [InlineData(nameof(OpenAIOptions.AdditionalAutonomousModels), true)]
    public async Task DiscoveryAndRolePreviewsUseAdmittedPolicy(string property, bool inFlight)
    {
        using var controlHandler = new GatedHandler(gated: false);
        using var control = Catalog(Options(property), controlHandler);
        var expected = await control.GetModelsAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        var options = Options(property);
        using var handler = new GatedHandler(gated: inFlight);
        using var catalog = Catalog(options, handler);
        if (!inFlight) AgentModelRoutingSnapshotTests.Mutate(options, property);
        var pending = catalog.GetModelsAsync(default);
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (inFlight) AgentModelRoutingSnapshotTests.Mutate(options, property);
        }
        finally { handler.Release.TrySetResult(); }
        var observed = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        AssertSamePolicy(expected, observed);
        Assert.Same(observed, await catalog.GetModelsAsync(default));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("/v1/models", handler.RequestUri?.AbsolutePath);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Equal("unit-test-key", handler.AuthorizationParameter);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels), true)]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels), true)]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels), false)]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels), true)]
    [InlineData(nameof(OpenAIOptions.AdditionalAutonomousModels), false)]
    [InlineData(nameof(OpenAIOptions.AdditionalAutonomousModels), true)]
    public async Task CallerNullReplacementCannotBreakDiscovery(string property, bool inFlight)
    {
        using var controlHandler = new GatedHandler(gated: false);
        using var control = Catalog(Options(property), controlHandler);
        var expected = await control.GetModelsAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        var options = Options(property);
        using var handler = new GatedHandler(gated: inFlight);
        using var catalog = Catalog(options, handler);
        void Mutate()
        {
            switch (property)
            {
                case nameof(OpenAIOptions.PreferredPlanningModels): options.PreferredPlanningModels = null!; break;
                case nameof(OpenAIOptions.PreferredCodingModels): options.PreferredCodingModels = null!; break;
                case nameof(OpenAIOptions.PreferredReviewModels): options.PreferredReviewModels = null!; break;
                default: options.AdditionalAutonomousModels = null!; break;
            }
        }
        if (!inFlight) Mutate();
        var pending = catalog.GetModelsAsync(default);
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (inFlight) Mutate();
        }
        finally { handler.Release.TrySetResult(); }
        AssertSamePolicy(expected, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(32, 8192, true, false)]
    [InlineData(32, 8192, true, true)]
    [InlineData(512, 1, false, false)]
    [InlineData(512, 1, false, true)]
    [InlineData(512, 0, false, false)]
    [InlineData(512, 0, false, true)]
    [InlineData(512, -1, false, false)]
    [InlineData(512, -1, false, true)]
    [InlineData(512, int.MaxValue, false, false)]
    [InlineData(512, int.MaxValue, false, true)]
    public async Task CatalogResponseReaderRetainsValidatedBudget(int admitted, int changed, bool rejected, bool inFlight)
    {
        var options = Options();
        options.MaxResponseCharacters = admitted;
        using var handler = new GatedHandler(gated: inFlight);
        using var catalog = Catalog(options, handler);
        if (!inFlight) options.MaxResponseCharacters = changed;
        var pending = catalog.GetModelsAsync(default);
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (inFlight) options.MaxResponseCharacters = changed;
        }
        finally { handler.Release.TrySetResult(); }
        if (rejected)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => pending);
            Assert.Contains($"exceeded {admitted} characters", error.Message, StringComparison.Ordinal);
        }
        else
        {
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("gpt-5.5", result.SelectedModelId);
            Assert.Equal(4, result.Models.Count);
            Assert.Same(result, await catalog.GetModelsAsync(default));
        }
        Assert.Equal(1, handler.Calls);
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
    public void ProviderRejectsCatalogPolicyDriftBeforeFactoryCallback(string property)
    {
        var options = Options(property);
        using var handler = new GatedHandler(gated: false);
        using var catalog = Catalog(options, handler);
        AgentModelRoutingSnapshotTests.Mutate(options, property);
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory();
        var failure = Assert.Throws<InvalidOperationException>(() =>
        {
            using var provider = Provider(options, catalog, factory);
        });
        Assert.Contains("routing", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, factory.IdentityReads);
        Assert.Empty(factory.Models);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CatalogProviderBindingDoesNotNormalizeRawPolicy(bool reorder)
    {
        var options = Options();
        options.AdditionalAutonomousModels = ["custom-alpha", "custom-beta"];
        using var handler = new GatedHandler(gated: false);
        using var catalog = Catalog(options, handler);
        if (reorder) options.AdditionalAutonomousModels.Reverse();
        else options.ModelId = " GPT-5.5 ";
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory();
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var provider = Provider(options, catalog, factory);
        });
        Assert.Equal(0, factory.IdentityReads);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("null-list")]
    [InlineData("null-entry")]
    [InlineData("blank-entry")]
    [InlineData("long-entry")]
    [InlineData("over-count")]
    public void InvalidInitialAdditionalAllowlistRejectedBeforeHttp(string malformed)
    {
        var options = Options();
        options.AdditionalAutonomousModels = malformed switch
        {
            "null-list" => null!,
            "null-entry" => [null!],
            "blank-entry" => [" "],
            "long-entry" => [new string('x', OpenAIOptions.MaximumModelIdCharacters + 1)],
            _ => Enumerable.Repeat("custom-alpha", OpenAIOptions.MaximumModelCatalogEntries + 1).ToList()
        };
        using var handler = new GatedHandler(gated: false);
        var error = Assert.ThrowsAny<ArgumentException>(() =>
        {
            using var catalog = Catalog(options, handler);
        });
        Assert.Equal(nameof(OpenAIOptions.AdditionalAutonomousModels), error.ParamName);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task MaximumAllowlistDuplicateCountAndLegacySelectionReasonArePreserved()
    {
        var options = Options();
        options.AdditionalAutonomousModels = Enumerable.Repeat("custom-alpha", OpenAIOptions.MaximumModelCatalogEntries).ToList();
        options.PreferredCodingModels = [];
        using var handler = new GatedHandler(gated: false);
        using var catalog = Catalog(options, handler);
        var result = await catalog.GetModelsAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("gpt-5.6", result.SelectedModelId);
        Assert.Equal("highest-version-gpt-model", result.SelectionReason);
        Assert.Equal(OpenAIOptions.MaximumModelCatalogEntries, options.AdditionalAutonomousModels.Count);
    }

    [Fact]
    public async Task EquivalentIndependentRoutingOptionsBindSuccessfully()
    {
        using var handler = new GatedHandler(gated: false);
        using var catalog = Catalog(Options(), handler);
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory();
        using var provider = Provider(Options(), catalog, factory);
        var route = await provider.GetAsync(new(AgentModelPurpose.Planning, 1, "reply"), [], default);
        var preview = await catalog.GetModelsAsync(default);
        Assert.Equal(preview.RoleSelections["Planning"], route.ModelId);
        Assert.Equal("gpt-5.5", Assert.Single(factory.Models));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task LegacyCustomCatalogRemainsCompatible()
    {
        var options = Options();
        var catalog = new AgentModelRoutingSnapshotTests.GatedCatalog(["gpt-5.5"], gated: false);
        var factory = new AgentModelRoutingSnapshotTests.RecordingFactory();
        using var provider = Provider(options, catalog, factory);
        Assert.Equal("gpt-5.5", (await provider.GetAsync(new(AgentModelPurpose.Planning, 1, "reply"), [], default)).ModelId);
        Assert.Equal(1, catalog.Calls);
    }

    internal static OpenAIOptions Options(string? property = null)
    {
        var options = AgentModelRoutingSnapshotTests.Options();
        if (property == nameof(OpenAIOptions.MinimumAutonomousModelVersion)) options.MinimumAutonomousModelVersion = "5.6";
        if (property == nameof(OpenAIOptions.AdditionalAutonomousModels)) options.MinimumAutonomousModelVersion = "99.0";
        return options;
    }

    internal static OpenAIModelCatalogService Catalog(OpenAIOptions options, GatedHandler handler) =>
        new(options, handler, NullLogger<OpenAIModelCatalogService>.Instance);

    internal static AgentChatCompletionProvider Provider(OpenAIOptions options, IOpenAIModelCatalog catalog,
        AgentModelRoutingSnapshotTests.RecordingFactory factory) =>
        new(catalog, options, OpenAIEndpointPolicy.Resolve(null), OpenAITransportPolicy.Resolve(null, false),
            factory, NullLogger<AgentChatCompletionProvider>.Instance);

    internal static void AssertSamePolicy(OpenAIModelCatalog expected, OpenAIModelCatalog observed)
    {
        Assert.Equal(expected.Endpoint, observed.Endpoint);
        Assert.Equal(expected.ConfiguredModelId, observed.ConfiguredModelId);
        Assert.Equal(expected.ConfiguredModelAvailable, observed.ConfiguredModelAvailable);
        Assert.Equal(expected.SelectedModelId, observed.SelectedModelId);
        Assert.Equal(expected.SelectedModelAvailable, observed.SelectedModelAvailable);
        Assert.Equal(expected.SelectionReason, observed.SelectionReason);
        Assert.Equal(expected.Models, observed.Models);
        Assert.Equal(expected.RoleSelections.OrderBy(x => x.Key), observed.RoleSelections.OrderBy(x => x.Key));
    }

    internal sealed class GatedHandler(bool gated) : HttpMessageHandler
    {
        private int _calls;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls => Volatile.Read(ref _calls);
        internal Uri? RequestUri { get; private set; }
        internal HttpMethod? Method { get; private set; }
        internal string? AuthorizationScheme { get; private set; }
        internal string? AuthorizationParameter { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            RequestUri = request.RequestUri;
            Method = request.Method;
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            Entered.TrySetResult();
            if (gated) await Release.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    data = new[] { "gpt-5.5", "gpt-5.6", "custom-alpha", "custom-beta" }.Select(id => new { id })
                }), Encoding.UTF8, "application/json")
            };
        }
    }
}
