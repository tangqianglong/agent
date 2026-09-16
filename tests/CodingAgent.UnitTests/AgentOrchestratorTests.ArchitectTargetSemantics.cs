using System.Text.Json;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> ArchitectTargetSemanticsCases()
    {
        foreach (var shape in new[] { "direct", "no-edge", "transitive-only", "architect-candidate",
            "custom-role", "empty-role", "normalized-path", "dot-not-canonicalized", "glob-not-expanded",
            "prefix-not-equal", "empty-targets", "multiple-targets", "duplicate-targets", "duplicate-edges",
            "validation-candidate", "validation-architect", "other-candidate", "successive-prefixes",
            "shared-prefix", "early-null-tail" })
        foreach (var reverse in new[] { false, true })
            yield return [shape, reverse];
    }

    [Theory]
    [MemberData(nameof(ArchitectTargetSemanticsCases))]
    public void ArchitectTargetSemantics_MatchesIndependentSmallPlanOracle(string shape, bool reverse)
    {
        var plan = ArchitectTargetSemanticsPlan(shape);
        if (reverse) plan.Steps.Reverse();
        var expected = JsonSerializer.Deserialize<TaskPlan>(JsonSerializer.Serialize(plan))!;
        var byId = expected.Steps.ToDictionary(step => step.Id, StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Deliberately small scalar oracle: exact direct edge, non-Architect role, any literal
        // normalized-path intersection. No production lookup helper or cached target set.
        foreach (var step in expected.Steps)
        {
            if (step.Title == "Run tests") { removed.Add(step.Id); continue; }
            if (!step.RequiredRole.Equals("Architect", StringComparison.OrdinalIgnoreCase)) continue;
            var matched = false;
            foreach (var candidate in expected.Steps)
            {
                if (ReferenceEquals(step, candidate) || candidate.RequiredRole.Equals("Architect", StringComparison.OrdinalIgnoreCase)) continue;
                if (!candidate.Dependencies.Any(id => string.Equals(id, step.Id, StringComparison.OrdinalIgnoreCase))) continue;
                foreach (var target in candidate.TargetFiles)
                {
                    foreach (var architectTarget in step.TargetFiles)
                        if (string.Equals(architectTarget.Replace('\\', '/').Trim(), target.Replace('\\', '/').Trim(), StringComparison.OrdinalIgnoreCase))
                        { matched = true; break; }
                    if (matched) break;
                }
                if (matched) break;
            }
            if (matched) removed.Add(step.Id);
        }
        IEnumerable<string> Expand(string id)
        {
            if (!removed.Contains(id)) { yield return id; yield break; }
            foreach (var child in byId[id].Dependencies)
            foreach (var terminal in Expand(child)) yield return terminal;
        }
        if (removed.Count > 0)
        {
            foreach (var step in expected.Steps.Where(step => !removed.Contains(step.Id)))
            {
                var dependencies = new List<string>();
                foreach (var dependency in step.Dependencies)
                foreach (var terminal in Expand(dependency))
                    if (!string.Equals(terminal, step.Id, StringComparison.OrdinalIgnoreCase) &&
                        !dependencies.Any(id => string.Equals(id, terminal, StringComparison.OrdinalIgnoreCase)))
                        dependencies.Add(terminal);
                step.Dependencies = dependencies;
            }
            expected.Steps.RemoveAll(step => removed.Contains(step.Id));
        }

        var actualRemoved = AgentOrchestrator.NormalizePlan(plan);

        Assert.Equal(removed.OrderBy(id => id, StringComparer.OrdinalIgnoreCase), actualRemoved);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(plan));
    }

    [Fact]
    public void ArchitectTargetSemantics_CacheDoesNotSurviveNormalizationCalls()
    {
        for (var i = 0; i < 8; i++)
        {
            var plan = ArchitectTargetSemanticsPlan(i % 2 == 0 ? "direct" : "no-edge");
            var removed = AgentOrchestrator.NormalizePlan(plan);
            Assert.Equal(i % 2 == 0 ? new[] { "a" } : Array.Empty<string>(), removed);
        }
        // Reuse the same producer object and target list after a completed call, not just IDs.
        var reused = ArchitectTargetSemanticsPlan("prefix-not-equal");
        var candidate = reused.Steps.Single(step => step.Id == "d");
        Assert.Empty(AgentOrchestrator.NormalizePlan(reused));
        candidate.TargetFiles[0] = "Sample.cs";
        Assert.Equal(new[] { "a" }, AgentOrchestrator.NormalizePlan(reused));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArchitectTargetSemantics_DoesNotSkipMalformedTargetsNeededForLaterArchitect(bool reverse)
    {
        var plan = ArchitectTargetSemanticsPlan("early-null-tail");
        var later = ArchitectTargetStep("later", "Architect", "Unmatched.cs", "BASE");
        plan.Steps.Insert(2, later);
        plan.Steps.Single(step => step.Id == "d").Dependencies.Add("later");
        if (reverse) plan.Steps.Reverse();
        var before = JsonSerializer.Serialize(plan);
        Assert.Throws<NullReferenceException>(() => AgentOrchestrator.NormalizePlan(plan));
        Assert.Equal(before, JsonSerializer.Serialize(plan));
    }

    private static TaskPlan ArchitectTargetSemanticsPlan(string shape)
    {
        var anchor = ArchitectTargetStep("base", "Developer", "Base.cs");
        var architect = ArchitectTargetStep("a", "Architect", "Sample.cs", "bAsE");
        var candidate = ArchitectTargetStep("d", "Developer", "Sample.cs", "A");
        var work = ArchitectTargetStep("work", "Developer", "Work.cs", "D", "a");
        var plan = new TaskPlan { Goal = "architect lookup", Summary = "unchanged metadata",
            Assumptions = ["small oracle"], Risks = ["none"], Steps = [anchor, architect, candidate, work] };
        switch (shape)
        {
            case "direct": break;
            case "no-edge": candidate.Dependencies = ["base"]; break;
            case "transitive-only":
                plan.Steps.Insert(2, ArchitectTargetStep("mid", "Developer", "Mid.cs", "A"));
                candidate.Dependencies = ["MID"]; break;
            case "architect-candidate": candidate.RequiredRole = "aRcHiTeCt"; break;
            case "custom-role": candidate.RequiredRole = "Reviewer"; break;
            case "empty-role": candidate.RequiredRole = ""; break;
            case "normalized-path": architect.TargetFiles = [" src\\Sample.cs "]; candidate.TargetFiles = ["SRC/SAMPLE.CS"]; break;
            case "dot-not-canonicalized": candidate.TargetFiles = ["./Sample.cs"]; break;
            case "glob-not-expanded": candidate.TargetFiles = ["*.cs"]; break;
            case "prefix-not-equal": candidate.TargetFiles = ["Sample.cs.extra"]; break;
            case "empty-targets": architect.TargetFiles = []; break;
            case "multiple-targets": architect.TargetFiles = ["Other.cs", "Sample.cs"]; candidate.TargetFiles = ["Unused.cs", "Sample.cs"]; break;
            case "duplicate-targets": candidate.TargetFiles = ["sAmPlE.cs", "Sample.cs"]; break;
            case "duplicate-edges": candidate.Dependencies = ["a", "A"]; break;
            case "validation-candidate": candidate.Title = "Run tests"; break;
            case "validation-architect": architect.Title = "Run tests"; candidate.Dependencies = ["base"]; break;
            case "other-candidate": plan.Steps.Insert(2, ArchitectTargetStep("other", "Developer", "Other.cs", "a")); break;
            case "successive-prefixes":
                architect.TargetFiles = ["First.cs"];
                plan.Steps.Insert(2, ArchitectTargetStep("second", "Architect", "Second.cs", "BASE"));
                candidate.Dependencies.Add("SECOND"); candidate.TargetFiles = ["First.cs", "Second.cs"]; break;
            case "shared-prefix":
                plan.Steps.Insert(2, ArchitectTargetStep("second", "Architect", "SAMPLE.CS", "BASE"));
                candidate.Dependencies.Add("SECOND"); break;
            case "early-null-tail": candidate.Title = "Run tests"; candidate.TargetFiles = ["Sample.cs", null!]; break;
            default: throw new ArgumentOutOfRangeException(nameof(shape));
        }
        return plan;
    }

    private static TaskStep ArchitectTargetStep(string id, string role, string target, params string[] dependencies) => new()
    {
        Id = id, Title = role == "Architect" ? "Define Sample contract" : $"Update {id}", RequiredRole = role,
        Dependencies = dependencies.ToList(), TargetFiles = [target], AllowedPaths = [target],
        AcceptanceCriteria = ["keep exact dependency order and metadata"]
    };
}
