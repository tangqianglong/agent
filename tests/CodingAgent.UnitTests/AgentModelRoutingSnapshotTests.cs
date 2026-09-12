using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace CodingAgent.UnitTests;

public sealed class AgentModelRoutingSnapshotTests
{
    [Theory]
    [InlineData(AgentModelPurpose.General, false)]
    [InlineData(AgentModelPurpose.General, true)]
    [InlineData(AgentModelPurpose.Planning, false)]
    [InlineData(AgentModelPurpose.Planning, true)]
    [InlineData(AgentModelPurpose.Coding, false)]
    [InlineData(AgentModelPurpose.Coding, true)]
    [InlineData(AgentModelPurpose.PatchSelection, false)]
    [InlineData(AgentModelPurpose.PatchSelection, true)]
    [InlineData(AgentModelPurpose.Reviewing, false)]
    [InlineData(AgentModelPurpose.Reviewing, true)]
    public async Task PreferredRouteRemainsAdmittedWhileCatalogPending(AgentModelPurpose purpose, bool replace)
    {
        var options = Options();
        var catalog = new GatedCatalog(["gpt-5.5", "gpt-5.6"]);
        var factory = new RecordingFactory();
        using var provider = Provider(options, catalog, factory);
        var pending = provider.GetAsync(new(purpose, 100, "reply"), [], default);
        try
        {
            await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (replace)
            {
                options.PreferredPlanningModels = ["gpt-5.6"];
                options.PreferredCodingModels = ["gpt-5.6"];
                options.PreferredReviewModels = ["gpt-5.6"];
            }
            else
            {
                options.PreferredPlanningModels[0] = "gpt-5.6";
                options.PreferredCodingModels[0] = "gpt-5.6";
                options.PreferredReviewModels[0] = "gpt-5.6";
            }
        }
        finally { catalog.Release.TrySetResult(); }
        var route = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("gpt-5.5", route.ModelId);
        Assert.Equal("gpt-5.5", Assert.Single(factory.Models));
        using var independent = Provider(options, new GatedCatalog(["gpt-5.5", "gpt-5.6"], gated: false), new());
        Assert.Equal("gpt-5.6", (await independent.GetAsync(new(purpose, 100, "reply"), [], default)).ModelId);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.ModelId), "gpt-5.5")]
    [InlineData(nameof(OpenAIOptions.AutoSelectModel), "gpt-5.6")]
    [InlineData(nameof(OpenAIOptions.AutonomousModelRouting), "gpt-5.6")]
    [InlineData(nameof(OpenAIOptions.MinimumAutonomousModelVersion), "gpt-5.6")]
    public async Task ScalarRouteRemainsAdmittedWhileCatalogPending(string property, string expected)
    {
        var options = Options();
        options.PreferredPlanningModels = [];
        if (property == nameof(OpenAIOptions.ModelId)) options.AutoSelectModel = false;
        if (property == nameof(OpenAIOptions.MinimumAutonomousModelVersion))
        {
            options.MinimumAutonomousModelVersion = "5.6";
            options.PreferredPlanningModels = ["gpt-5.5"];
        }
        var catalog = new GatedCatalog(["gpt-5.5", "gpt-5.6"]);
        var factory = new RecordingFactory();
        using var provider = Provider(options, catalog, factory);
        var pending = provider.GetAsync(new(AgentModelPurpose.Planning, 1, "reply"), [], default);
        try
        {
            await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Mutate(options, property);
        }
        finally { catalog.Release.TrySetResult(); }
        Assert.Equal(expected, (await pending.WaitAsync(TimeSpan.FromSeconds(5))).ModelId);
        Assert.Equal(expected, Assert.Single(factory.Models));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdditionalAllowlistRemainsAdmitted(bool replace)
    {
        var options = Options();
        options.MinimumAutonomousModelVersion = "99.0";
        options.AdditionalAutonomousModels = ["custom-alpha"];
        var catalog = new GatedCatalog(["custom-alpha", "custom-beta"]);
        var factory = new RecordingFactory();
        using var provider = Provider(options, catalog, factory);
        var pending = provider.GetAsync(new(AgentModelPurpose.Planning, 1, "reply"), [], default);
        try
        {
            await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (replace) options.AdditionalAutonomousModels = ["custom-beta"];
            else options.AdditionalAutonomousModels[0] = "custom-beta";
        }
        finally { catalog.Release.TrySetResult(); }
        Assert.Equal("custom-alpha", (await pending.WaitAsync(TimeSpan.FromSeconds(5))).ModelId);
        Assert.Equal("custom-alpha", Assert.Single(factory.Models));
    }

    [Theory]
    [InlineData("gpt-5.5", "gpt-5.6")]
    [InlineData("gpt-5.5", "")]
    [InlineData("", "gpt-5.6")]
    public async Task CatalogFallbackUsesOnlyAdmittedConfiguredModel(string admitted, string changed)
    {
        var options = Options();
        options.ModelId = admitted;
        var failure = new HttpRequestException("synthetic catalog outage");
        var catalog = new GatedCatalog([], failure);
        var factory = new RecordingFactory();
        using var provider = Provider(options, catalog, factory);
        var pending = provider.GetAsync(new(AgentModelPurpose.Planning, 1, "reply"), [], default);
        try
        {
            await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            options.ModelId = changed;
        }
        finally { catalog.Release.TrySetResult(); }
        if (admitted.Length == 0)
        {
            Assert.Same(failure, await Assert.ThrowsAsync<HttpRequestException>(() => pending));
            Assert.Empty(factory.Models);
        }
        else
        {
            var route = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(admitted, route.ModelId);
            Assert.Equal("catalog-unavailable-configured-fallback", route.SelectionReason);
            Assert.Equal(admitted, Assert.Single(factory.Models));
        }
    }

    [Theory]
    [InlineData("null-list")]
    [InlineData("null-entry")]
    [InlineData("blank-entry")]
    [InlineData("long-entry")]
    [InlineData("over-count")]
    public void InvalidAdditionalAllowlistRejectedBeforeDependencyCallbacks(string malformed)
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
        var catalog = new GatedCatalog([], gated: false);
        var factory = new RecordingFactory();
        var error = Assert.ThrowsAny<ArgumentException>(() => Provider(options, catalog, factory));
        Assert.Equal(nameof(OpenAIOptions.AdditionalAutonomousModels), error.ParamName);
        Assert.Equal(0, catalog.Calls);
        Assert.Equal(0, factory.IdentityReads);
        Assert.Empty(factory.Models);
    }

    [Fact]
    public async Task MaximumAdditionalCountAndDuplicateValuesRemainValid()
    {
        var options = Options();
        options.AdditionalAutonomousModels = Enumerable.Repeat("custom-alpha", OpenAIOptions.MaximumModelCatalogEntries).ToList();
        using var provider = Provider(options, new GatedCatalog(["custom-alpha"], gated: false), new());
        Assert.Equal("custom-alpha", (await provider.GetAsync(new(AgentModelPurpose.Planning, 1, "reply"), [], default)).ModelId);
        Assert.Equal(OpenAIOptions.MaximumModelCatalogEntries, options.AdditionalAutonomousModels.Count);
    }

    [Fact]
    public async Task SnapshotPrecedesExternalFactoryIdentityCallback()
    {
        var options = Options();
        options.AutoSelectModel = false;
        var factory = new RecordingFactory(onIdentity: () => options.ModelId = "gpt-5.6");
        using var provider = Provider(options, new GatedCatalog(["gpt-5.5", "gpt-5.6"], gated: false), factory);
        Assert.Equal("gpt-5.5", (await provider.GetAsync(new(AgentModelPurpose.Planning, 1, "reply"), [], default)).ModelId);
        Assert.Equal("gpt-5.5", Assert.Single(factory.Models));
    }

    [Fact]
    public async Task PendingCatalogCancellationNeverCreatesModelClient()
    {
        var options = Options();
        var catalog = new GatedCatalog(["gpt-5.5"]);
        var factory = new RecordingFactory();
        using var provider = Provider(options, catalog, factory);
        using var cancellation = new CancellationTokenSource();
        var pending = provider.GetAsync(new(AgentModelPurpose.Planning, 1, "reply"), [], cancellation.Token);
        try
        {
            await catalog.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            options.ModelId = "gpt-5.6";
            cancellation.Cancel();
        }
        finally { catalog.Release.TrySetResult(); }
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Empty(factory.Models);
    }

    internal static OpenAIOptions Options() => new()
    {
        ApiKey = "unit-test-key", ModelId = "gpt-5.5", RetryBaseDelayMilliseconds = 0,
        PreferredPlanningModels = ["gpt-5.5"], PreferredCodingModels = ["gpt-5.5"],
        PreferredReviewModels = ["gpt-5.5"], AdditionalAutonomousModels = ["custom-alpha"]
    };

    internal static void Mutate(OpenAIOptions options, string property)
    {
        switch (property)
        {
            case nameof(OpenAIOptions.ModelId): options.ModelId = "gpt-5.6"; break;
            case nameof(OpenAIOptions.AutoSelectModel): options.AutoSelectModel = false; break;
            case nameof(OpenAIOptions.AutonomousModelRouting): options.AutonomousModelRouting = false; break;
            case nameof(OpenAIOptions.MinimumAutonomousModelVersion): options.MinimumAutonomousModelVersion = "5.5"; break;
            case nameof(OpenAIOptions.PreferredPlanningModels): options.PreferredPlanningModels[0] = "gpt-5.6"; break;
            case nameof(OpenAIOptions.PreferredCodingModels): options.PreferredCodingModels[0] = "gpt-5.6"; break;
            case nameof(OpenAIOptions.PreferredReviewModels): options.PreferredReviewModels[0] = "gpt-5.6"; break;
            case nameof(OpenAIOptions.AdditionalAutonomousModels): options.AdditionalAutonomousModels[0] = "custom-beta"; break;
            default: throw new ArgumentException("Unknown test property.", nameof(property));
        }
    }

    internal static AgentChatCompletionProvider Provider(OpenAIOptions options, GatedCatalog catalog, RecordingFactory factory) =>
        new(catalog, options, NullEndpoint, NullTransport, factory, NullLogger<AgentChatCompletionProvider>.Instance);
    private static OpenAIEndpointDescriptor NullEndpoint => OpenAIEndpointPolicy.Resolve(null);
    private static OpenAITransportDescriptor NullTransport => OpenAITransportPolicy.Resolve(null, false);

    internal sealed class GatedCatalog(string[] models, Exception? failure = null, bool gated = true) : IOpenAIModelCatalog
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls { get; private set; }
        public async Task<OpenAIModelCatalog> GetModelsAsync(CancellationToken cancellationToken)
        {
            Calls++;
            Entered.TrySetResult();
            if (gated) await Release.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is not null) throw failure;
            return new("test-endpoint", "", false, "", false, "test", models, DateTimeOffset.UnixEpoch);
        }
    }

    internal sealed class RecordingFactory(IChatCompletionService? chat = null, Action? onIdentity = null) : IAgentKernelFactory
    {
        internal List<string> Models { get; } = [];
        internal int IdentityReads { get; private set; }
        public string EndpointFingerprint
        {
            get { IdentityReads++; onIdentity?.Invoke(); return NullEndpoint.EndpointFingerprint; }
        }
        public string TransportFingerprint => NullTransport.TransportFingerprint;
        public AgentKernelInstance Create(string modelId, string selectionReason)
        {
            Models.Add(modelId);
            return new(new(modelId, selectionReason, Kernel.CreateBuilder().Build(), chat!), new NoopLifetime());
        }
        private sealed class NoopLifetime : IDisposable { public void Dispose() { } }
    }
}
