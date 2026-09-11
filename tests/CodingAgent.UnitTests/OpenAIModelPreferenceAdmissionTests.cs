using System.Globalization;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelPreferenceAdmissionTests
{
    private const string Canary = "preference-secret-must-not-appear";
    private static readonly string[] OptionNames =
    [
        nameof(OpenAIOptions.PreferredPlanningModels),
        nameof(OpenAIOptions.PreferredCodingModels),
        nameof(OpenAIOptions.PreferredReviewModels)
    ];
    private static readonly string[] Models = ["gpt-5.5", "gpt-5.6", "gpt-5.10", "codex-auto-review"];

    public static IEnumerable<object[]> InvalidPreferences()
    {
        foreach (var name in OptionNames)
        foreach (var kind in new[]
        {
            "NullList", "NullElement", "EmptyElement", "WhitespaceElement", "OversizedId",
            "OversizedRawAlias", "TooManyEntries", "DuplicateExact", "DuplicateCase", "DuplicateTrim"
        })
            yield return [name, kind];
    }

    public static IEnumerable<object[]> InvalidConfigurations()
    {
        foreach (var name in OptionNames)
        foreach (var kind in new[]
        {
            "WhitespaceElement", "OversizedId", "TooManyEntries", "DuplicateExact", "DuplicateCase", "DuplicateTrim"
        })
        foreach (var runsWorker in new[] { false, true })
            yield return [name, kind, runsWorker];
    }

    public static IEnumerable<object[]> RouterAmbiguities()
    {
        foreach (var purpose in Enum.GetValues<AgentModelPurpose>())
        foreach (var kind in new[] { "DuplicateExact", "DuplicateCase", "DuplicateTrim" })
            yield return [purpose, kind];
    }

    [Theory]
    [MemberData(nameof(InvalidPreferences))]
    public void Validation_RejectsInvalidListsWithoutEchoOrMutation(string name, string kind)
    {
        var options = new OpenAIOptions();
        var values = Invalid(kind);
        Set(options, name, values);
        var before = values?.ToArray();

        var exception = Assert.Throws<ArgumentException>(options.ValidateProductionRanges);

        AssertSafeError(exception, name);
        Assert.Same(values, Get(options, name));
        Assert.Equal(before, values?.ToArray());
    }

    [Theory]
    [MemberData(nameof(InvalidConfigurations))]
    public void Registration_RejectsBoundInvalidPreferencesBeforeAnyServices(
        string name, string kind, bool runsWorker)
    {
        var values = Invalid(kind)!;
        var configuration = Configuration(name, values);
        var bound = configuration.GetSection(OpenAIOptions.SectionName).Get<OpenAIOptions>()!;
        Assert.Equal(values, Get(bound, name));
        var services = new ServiceCollection();

        var exception = Assert.Throws<ArgumentException>(() =>
            services.AddCodingAgent(configuration, runsWorker: runsWorker));

        AssertSafeError(exception, name);
        Assert.Empty(services);
    }

    [Theory]
    [MemberData(nameof(RouterAmbiguities))]
    public void RawRouter_ProvesDuplicateAliasAmbiguityOutsideAdmission(
        AgentModelPurpose purpose, string kind)
    {
        // Deliberately bypass validation to preserve proof of the actual router failure.
        var options = new OpenAIOptions();
        Set(options, NameFor(purpose), Invalid(kind));

        Assert.Throws<ArgumentException>(() => OpenAIModelRouter.Route(
            options, Models, new AgentModelRequest(purpose, 1000, "TestResponse")));
    }

    [Theory]
    [InlineData(AgentModelPurpose.General, 3500)]
    [InlineData(AgentModelPurpose.Planning, 4000)]
    [InlineData(AgentModelPurpose.Coding, 2500)]
    [InlineData(AgentModelPurpose.PatchSelection, 4000)]
    [InlineData(AgentModelPurpose.Reviewing, 3500)]
    public void ValidBoundPreferences_PreserveEveryCandidateAndCallerList(
        AgentModelPurpose purpose, int roleScore)
    {
        var name = NameFor(purpose);
        List<string> values = [" GPT-5.5 ", "gpt-5.10", "unknown-model", "gpt-5.3", "codex-auto-review"];
        var configuration = Configuration(name, values);
        var options = configuration.GetSection(OpenAIOptions.SectionName).Get<OpenAIOptions>()!;
        var reference = Get(options, name);
        Assert.Equal(values, reference);
        var request = new AgentModelRequest(purpose, 1000, "TestResponse");
        var before = OpenAIModelRouter.Route(options, Models, request);

        options.ValidateProductionRanges();
        var after = OpenAIModelRouter.Route(options, Models, request);
        var services = new ServiceCollection();
        services.AddCodingAgent(configuration, runsWorker: false);
        var registered = Assert.IsType<OpenAIOptions>(Assert.Single(
            services, descriptor => descriptor.ServiceType == typeof(OpenAIOptions)).ImplementationInstance);
        var registeredRoute = OpenAIModelRouter.Route(registered, Models, request);

        Assert.Equal(before.ToArray(), after.ToArray());
        Assert.Equal(before.ToArray(), registeredRoute.ToArray());
        Assert.Same(reference, Get(options, name));
        Assert.Equal(values, Get(options, name));
        Assert.Equal(values, Get(registered, name));
        var preferredGpt = Assert.Single(after, item => item.ModelId == "gpt-5.5");
        var reviewPurpose = purpose is AgentModelPurpose.PatchSelection or AgentModelPurpose.Reviewing;
        Assert.Equal(reviewPurpose ? "codex-auto-review" : "gpt-5.5", after[0].ModelId);
        Assert.Equal(100_000 + roleScore, preferredGpt.RoleScore);
        Assert.Equal($"preferred-{purpose.ToString().ToLowerInvariant()}-model", preferredGpt.Reason);
        Assert.Equal("000000000005.000000000005", preferredGpt.VersionKey);
        Assert.DoesNotContain(after, item => item.ModelId is "unknown-model" or "gpt-5.3");
        Assert.Equal(purpose is AgentModelPurpose.PatchSelection or AgentModelPurpose.Reviewing,
            after.Any(item => item.ModelId == "codex-auto-review"));
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels))]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels))]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels))]
    public void DefaultsAndInclusiveBounds_AreAcceptedWithoutMutation(string name)
    {
        var options = new OpenAIOptions();
        options.ValidateProductionRanges();
        Assert.All(OptionNames, property => Assert.Empty(Get(options, property)!));
        List<string> values = [new string('m', OpenAIOptions.MaximumModelIdCharacters)];
        Set(options, name, values);
        options.ValidateProductionRanges();
        Assert.Same(values, Get(options, name));
        Assert.Equal(OpenAIOptions.MaximumModelIdCharacters, Assert.Single(values).Length);

        values = Enumerable.Range(0, OpenAIOptions.MaximumModelCatalogEntries)
            .Select(index => $"gpt-5.5-{index:D4}").ToList();
        var before = values.ToArray();
        Set(options, name, values);
        options.ValidateProductionRanges();
        Assert.Same(values, Get(options, name));
        Assert.Equal(before, values);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels))]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels))]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels))]
    public void DormantPreferences_FailClosedEvenWithAutomaticRoutingDisabled(string name)
    {
        var options = new OpenAIOptions { AutoSelectModel = false, AutonomousModelRouting = false };
        Set(options, name, Invalid("DuplicateTrim"));

        AssertSafeError(Assert.Throws<ArgumentException>(options.ValidateProductionRanges), name);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels))]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels))]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels))]
    public void IdentityComparison_IsOrdinalEvenUnderTurkishCulture(string name)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("tr-TR");
            var options = new OpenAIOptions();
            List<string> distinct = ["gpt-5.5-I", "gpt-5.5-ı"];
            Set(options, name, distinct);
            options.ValidateProductionRanges();
            Assert.Same(distinct, Get(options, name));
            Set(options, name, ["gpt-5.5-I", "gpt-5.5-i"]);

            AssertSafeError(Assert.Throws<ArgumentException>(options.ValidateProductionRanges), name);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.PreferredPlanningModels))]
    [InlineData(nameof(OpenAIOptions.PreferredCodingModels))]
    [InlineData(nameof(OpenAIOptions.PreferredReviewModels))]
    public void CatalogConstructor_RejectsBeforeHttpAndBeforeTakingHandlerOwnership(string name)
    {
        var options = new OpenAIOptions();
        Set(options, name, Invalid("DuplicateTrim"));
        using var handler = new RecordingHandler();

        var exception = Assert.Throws<ArgumentException>(() =>
        {
            using var catalog = new OpenAIModelCatalogService(
                options, handler, NullLogger<OpenAIModelCatalogService>.Instance);
        });

        AssertSafeError(exception, name);
        Assert.Equal(0, handler.SendCount);
        Assert.Equal(0, handler.DisposeCount);
    }

    private static IConfigurationRoot Configuration(string name, IReadOnlyList<string> values) =>
        new ConfigurationBuilder().AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(values.Select((value, index) =>
                new KeyValuePair<string, string?>($"OpenAI:{name}:{index}", value)))
            .Build();

    private static void AssertSafeError(ArgumentException exception, string name)
    {
        Assert.Equal(name, exception.ParamName);
        Assert.Contains($"OpenAI:{name}", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("gpt-5.5", exception.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Null(exception.InnerException);
    }

    private static List<string>? Invalid(string kind) => kind switch
    {
        "NullList" => null,
        "NullElement" => [Canary, null!],
        "EmptyElement" => [Canary, ""],
        "WhitespaceElement" => [Canary, " \t\u2003\r\n"],
        "OversizedId" => [Canary + new string('x', OpenAIOptions.MaximumModelIdCharacters)],
        "OversizedRawAlias" => [" " + new string('x', OpenAIOptions.MaximumModelIdCharacters)],
        "TooManyEntries" => Enumerable.Range(0, OpenAIOptions.MaximumModelCatalogEntries + 1)
            .Select(index => $"{Canary}-{index:D4}").ToList(),
        "DuplicateExact" => [Canary, "gpt-5.5", "gpt-5.5"],
        "DuplicateCase" => [Canary, "gpt-5.5", "GPT-5.5"],
        "DuplicateTrim" => [Canary, "gpt-5.5", " \tGPT-5.5\u2003"],
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string NameFor(AgentModelPurpose purpose) => purpose switch
    {
        AgentModelPurpose.Planning => nameof(OpenAIOptions.PreferredPlanningModels),
        AgentModelPurpose.PatchSelection or AgentModelPurpose.Reviewing => nameof(OpenAIOptions.PreferredReviewModels),
        _ => nameof(OpenAIOptions.PreferredCodingModels)
    };

    private static List<string>? Get(OpenAIOptions options, string name) => name switch
    {
        nameof(OpenAIOptions.PreferredPlanningModels) => options.PreferredPlanningModels,
        nameof(OpenAIOptions.PreferredCodingModels) => options.PreferredCodingModels,
        nameof(OpenAIOptions.PreferredReviewModels) => options.PreferredReviewModels,
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private static void Set(OpenAIOptions options, string name, List<string>? values)
    {
        switch (name)
        {
            case nameof(OpenAIOptions.PreferredPlanningModels): options.PreferredPlanningModels = values!; break;
            case nameof(OpenAIOptions.PreferredCodingModels): options.PreferredCodingModels = values!; break;
            case nameof(OpenAIOptions.PreferredReviewModels): options.PreferredReviewModels = values!; break;
            default: throw new ArgumentOutOfRangeException(nameof(name));
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int SendCount { get; private set; }
        public int DisposeCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SendCount++;
            throw new InvalidOperationException("Admission tests must not send provider requests.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
        }
    }
}
