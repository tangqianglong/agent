using System.Reflection;
using System.Text.Json;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    private static readonly string[] RawPolicyLimits =
        [nameof(AgentOptions.MaxRawPlanSteps), nameof(AgentOptions.MaxRawPlanCollectionEntries), nameof(AgentOptions.MaxRawPlanCharacters)];
    private static readonly int[] RawPolicyHardMaximums = [65_536, 1_000_000, 16_000_000];

    [Fact]
    public void RawPlanPolicy_DefaultsAndBindingAreExplicitAndIndependent()
    {
        var defaults = new AgentOptions();
        Assert.Equal(4_096, defaults.MaxRawPlanSteps);
        Assert.Equal(32_768, defaults.MaxRawPlanCollectionEntries);
        Assert.Equal(1_048_576, defaults.MaxRawPlanCharacters);
        Assert.Equal(65_536, AgentOptions.MaximumRawPlanSteps);
        Assert.Equal(1_000_000, AgentOptions.MaximumRawPlanCollectionEntries);
        Assert.Equal(16_000_000, AgentOptions.MaximumRawPlanCharacters);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agent:MaxRawPlanSteps"] = "1", ["Agent:MaxRawPlanCollectionEntries"] = "13",
            ["Agent:MaxRawPlanCharacters"] = "97"
        }).Build();
        var bound = configuration.GetSection("Agent").Get<AgentOptions>()!;
        bound.ValidateProductionRanges();
        Assert.Equal(1, bound.MaxRawPlanSteps); // A tighter raw-step budget than the effective limit is valid.
        Assert.Equal(48, bound.MaxPlanSteps);
        Assert.Equal(13, bound.MaxRawPlanCollectionEntries);
        Assert.Equal(97, bound.MaxRawPlanCharacters);
    }

    [Fact]
    public void RawPlanPolicy_ApiDefaultsMatchThePublishedAdmissionDefaults()
    {
        var path = Path.Combine(RepositoryTestPaths.FindRepositoryRoot(), "src", "CodingAgent.Api", "appsettings.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var agent = document.RootElement.GetProperty("Agent");
        Assert.Equal(4_096, agent.GetProperty("MaxRawPlanSteps").GetInt32());
        Assert.Equal(32_768, agent.GetProperty("MaxRawPlanCollectionEntries").GetInt32());
        Assert.Equal(1_048_576, agent.GetProperty("MaxRawPlanCharacters").GetInt32());
    }

    public static IEnumerable<object[]> RawPolicyInvalidLimits()
    {
        for (var index = 0; index < RawPolicyLimits.Length; index++)
            foreach (var value in new[] { int.MinValue, -1, 0, RawPolicyHardMaximums[index] + 1, int.MaxValue })
                yield return [RawPolicyLimits[index], value];
    }

    [Theory]
    [MemberData(nameof(RawPolicyInvalidLimits))]
    public void RawPlanPolicy_StartupRejectsInvalidLimits(string property, int value)
    {
        var options = new AgentOptions();
        RawPolicySet(options, property, value);
        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);
        Assert.Contains("Agent:" + property, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(RawPolicyInvalidLimits))]
    public async Task RawPlanPolicy_DirectRuntimeDoesNotClampOrDisableInvalidLimits(string property, int value) =>
        await RawPolicyAssertRunAsync(RawPolicyPlan(), options => RawPolicySet(options, property, value), property);

    public static IEnumerable<object[]> RawPolicyValidLimits()
    {
        for (var index = 0; index < RawPolicyLimits.Length; index++)
            foreach (var value in new[] { 1, RawPolicyHardMaximums[index] })
                yield return [RawPolicyLimits[index], value];
    }

    [Theory]
    [MemberData(nameof(RawPolicyValidLimits))]
    public void RawPlanPolicy_StartupAcceptsInclusiveConfiguredRange(string property, int value)
    {
        var options = new AgentOptions();
        RawPolicySet(options, property, value);
        options.ValidateProductionRanges();
    }

    public static IEnumerable<object[]> RawPolicyConfiguredBoundaries()
    {
        foreach (var property in RawPolicyLimits)
            foreach (var excess in new[] { false, true }) yield return [property, excess];
    }

    [Theory]
    [MemberData(nameof(RawPolicyConfiguredBoundaries))]
    public async Task RawPlanPolicy_ConfiguredBudgetsCountAggregateOccurrences(string property, bool excess)
    {
        var plan = RawPolicyPlan();
        var count = RawPolicyCount(plan, property);
        await RawPolicyAssertRunAsync(plan, options => RawPolicySet(options, property, count - (excess ? 1 : 0)),
            excess ? property : null);
    }

    public static IEnumerable<object[]> RawPolicyMutationCases()
    {
        foreach (var property in RawPolicyLimits)
            foreach (var phase in new[] { "planner", "planning.started" })
                foreach (var grow in new[] { false, true }) yield return [property, phase, grow];
    }

    [Theory]
    [MemberData(nameof(RawPolicyMutationCases))]
    public async Task RawPlanPolicy_CollaboratorsCannotGrowOrShrinkCapturedAdmission(string property, string phase, bool grow)
    {
        var plan = RawPolicyPlan();
        var count = RawPolicyCount(plan, property);
        AgentOptions? retained = null;
        var fired = false;
        await RawPolicyAssertRunAsync(plan, options =>
        {
            retained = options;
            RawPolicySet(options, property, count - (grow ? 1 : 0));
        }, grow ? property : null, phase, () =>
        {
            fired = true;
            RawPolicySet(retained!, property, count - (grow ? 0 : 1));
        });
        Assert.True(fired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawPlanPolicy_NullMetadataIsCountedWithoutRewriting(bool excess)
    {
        var step = new TaskStep
        {
            // RequiredRole is not optional: the existing normalizer requires a valid role.
            Id = "work", Title = "Update Sample", Description = null!, Module = null!, RequiredRole = "Developer",
            AcceptanceCriteria = null!, AllowedPaths = ["Sample.cs"], TargetFiles = ["Sample.cs"]
        };
        var module = new ProjectModule { Name = null!, RootPath = null!, Dependencies = null!, Owners = null! };
        var plan = new TaskPlan { Goal = "goal", Summary = null!, Assumptions = [null!], Risks = null!, Modules = [null!, module], Steps = [step] };
        // One step, two module slots, one null assumption slot, two scope slots: six entries.
        var result = await RawPolicyAssertRunAsync(plan, options => options.MaxRawPlanCollectionEntries = excess ? 5 : 6,
            excess ? nameof(AgentOptions.MaxRawPlanCollectionEntries) : null);
        if (!excess)
        {
            Assert.Null(result.Plan!.Summary);
            Assert.Null(result.Plan.Risks);
            Assert.Null(Assert.Single(result.Plan.Assumptions));
            Assert.Null(result.Plan.Modules[0]);
            Assert.Null(result.Plan.Modules[1].Dependencies);
            Assert.Null(result.Plan.Modules[1].Owners);
            Assert.Null(result.Plan.Steps[0].AcceptanceCriteria);
            Assert.Equal("Developer", result.Plan.Steps[0].RequiredRole);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawPlanPolicy_CharactersAreUtf16CodeUnitsNotScalarOrUtf8Counts(bool excess)
    {
        var plan = RawPolicyPlan();
        plan.Summary = "\U0001F600";
        Assert.Equal(2, plan.Summary.Length);
        var count = RawPlanCharacterCount(plan);
        await RawPolicyAssertRunAsync(plan, options => options.MaxRawPlanCharacters = count - (excess ? 1 : 0),
            excess ? nameof(AgentOptions.MaxRawPlanCharacters) : null);
    }

    [Theory]
    [InlineData("steps")]
    [InlineData("entries")]
    [InlineData("characters")]
    public void RawPlanPolicy_DiagnosticsAreBoundedAndDoNotEchoRawData(string dimension)
    {
        var plan = RawPolicyPlan();
        const string secret = "raw-data-must-not-be-echoed";
        plan.Goal = new string('x', 5_000) + secret;
        var before = JsonSerializer.Serialize(plan);
        var error = Assert.Throws<InvalidOperationException>(() => OrchestrationRawPlanAdmission.Validate(plan,
            dimension == "steps" ? 1 : 4_096, dimension == "entries" ? 1 : 32_768, dimension == "characters" ? 1 : 1_048_576));
        Assert.InRange(error.Message.Length, 1, 128);
        Assert.DoesNotContain(secret, error.Message, StringComparison.Ordinal);
        Assert.Equal(before, JsonSerializer.Serialize(plan));
    }

    [Fact]
    public void RawPlanPolicy_DtoSchemaRequiresExplicitBudgetReviewForEveryField()
    {
        var schemas = new (Type Type, Dictionary<string, Type> Properties)[]
        {
            (typeof(TaskPlan), new()
            {
                ["Goal"] = typeof(string), ["Summary"] = typeof(string), ["Assumptions"] = typeof(List<string>),
                ["Risks"] = typeof(List<string>), ["Modules"] = typeof(List<ProjectModule>), ["Steps"] = typeof(List<TaskStep>)
            }),
            (typeof(ProjectModule), new()
            {
                ["Name"] = typeof(string), ["RootPath"] = typeof(string), ["Dependencies"] = typeof(List<string>), ["Owners"] = typeof(List<string>)
            }),
            (typeof(TaskStep), new()
            {
                ["Id"] = typeof(string), ["Title"] = typeof(string), ["Description"] = typeof(string), ["Module"] = typeof(string),
                ["RequiredRole"] = typeof(string), ["Dependencies"] = typeof(List<string>), ["TargetFiles"] = typeof(List<string>),
                ["AllowedPaths"] = typeof(List<string>), ["AcceptanceCriteria"] = typeof(List<string>), ["Status"] = typeof(WorkItemStatus)
            })
        };
        foreach (var schema in schemas)
        {
            var actual = schema.Type.GetProperties(BindingFlags.Public | BindingFlags.Instance).ToDictionary(property => property.Name);
            Assert.Equal(schema.Properties.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
            foreach (var (name, type) in schema.Properties) Assert.Equal(type, actual[name].PropertyType);
            Assert.Empty(schema.Type.GetFields(BindingFlags.Public | BindingFlags.Instance));
        }
    }

    private static void RawPolicySet(AgentOptions options, string property, int value) =>
        typeof(AgentOptions).GetProperty(property)!.SetValue(options, value);

    private static int RawPolicyCount(TaskPlan plan, string property) => property switch
    {
        nameof(AgentOptions.MaxRawPlanSteps) => plan.Steps.Count,
        nameof(AgentOptions.MaxRawPlanCollectionEntries) => RawPlanEntryCount(plan),
        nameof(AgentOptions.MaxRawPlanCharacters) => RawPlanCharacterCount(plan),
        _ => throw new ArgumentOutOfRangeException(nameof(property))
    };

    private static TaskPlan RawPolicyPlan()
    {
        // Aliased lists/modules and repeated string objects must be charged per occurrence,
        // not once per reference. No single field by itself accounts for the total budget.
        var shared = new List<string> { "same", "same" };
        var module = new ProjectModule { Name = "mod", RootPath = "src", Dependencies = shared, Owners = shared };
        return new TaskPlan
        {
            Goal = "raw policy", Summary = "summary", Assumptions = shared, Risks = shared, Modules = [module, module],
            Steps =
            [
                new TaskStep { Id = "work", Title = "Update Sample", AllowedPaths = ["Sample.cs"], TargetFiles = ["Sample.cs"] },
                new TaskStep { Id = "verify", Title = "Run tests", Description = "discarded", Dependencies = ["work"],
                    AllowedPaths = shared, TargetFiles = shared, AcceptanceCriteria = shared }
            ]
        };
    }

    private async Task<AgentRunResult> RawPolicyAssertRunAsync(TaskPlan plan, Action<AgentOptions> configure,
        string? rejectedLimit, string? mutationPhase = null, Action? mutate = null)
    {
        var before = JsonSerializer.Serialize(plan);
        using var cancellation = new CancellationTokenSource();
        var reporter = new RunPolicyReporter(progress =>
        {
            if (progress.EventType == mutationPhase) mutate!();
            if (progress.EventType == "plan.created") cancellation.Cancel();
        });
        var planner = new RunPolicyCallbackPlanner((_, _) =>
        {
            if (mutationPhase == "planner") mutate!();
            return Task.FromResult(plan);
        });
        var developer = new PlanExpansionUnexpectedDeveloper();
        var commands = new RecordingCommandContextDotnetTool();
        var locks = new TrackingProjectLockProvider();
        var memory = new RecordingConversationMemory();
        var sut = CreateOrchestrator(new FakeReviewer(0), 2, planner: planner, developer: developer,
            dotnetTool: commands, projectLockProvider: locks, conversationMemory: memory, configureOptions: options =>
            {
                options.MaxPlanSteps = 1;
                configure(options);
            });
        var result = await sut.RunAsync(new AgentRunRequest { Task = "Make Sample sealed", ProjectPath = _project }, reporter, cancellation.Token);
        if (rejectedLimit is not null)
        {
            Assert.Equal(AgentRunStatus.Failed, result.Status);
            Assert.Contains(rejectedLimit, result.FailureReason, StringComparison.Ordinal);
            Assert.Null(result.Plan);
            Assert.DoesNotContain(reporter.Events, progress => progress.EventType == "plan.created");
            Assert.DoesNotContain(memory.Additions, entry => entry.Type == ConversationEntryType.Plan);
            Assert.Equal(before, JsonSerializer.Serialize(plan));
        }
        else
        {
            Assert.Equal(AgentRunStatus.Cancelled, result.Status);
            Assert.Single(result.Plan!.Steps);
            Assert.Equal("Update Sample", result.Plan.Steps[0].Title);
            Assert.Single(reporter.Events, progress => progress.EventType == "plan.created");
            Assert.Single(memory.Additions, entry => entry.Type == ConversationEntryType.Plan);
        }
        Assert.Equal(0, developer.Calls);
        Assert.Empty(commands.Operations);
        Assert.Empty(result.Changes);
        Assert.DoesNotContain(reporter.Events, progress => progress.EventType is "development.batch.started" or "patch.created" or "run.completed");
        Assert.True(locks.Lease?.DisposeCalled);
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        return result;
    }
}
