using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Orchestration;

/// <summary>
/// Bounds raw plan vertices, collection slots and UTF-16 string occurrences before any
/// normalization. Does not copy or deduplicate producer data, and is not an atomic snapshot
/// against concurrent producer mutation or a bound on total process memory or elapsed time.
/// </summary>
internal static class OrchestrationRawPlanAdmission
{
    public static void Validate(TaskPlan plan, int maxSteps, int maxEntries, int maxCharacters)
    {
        // Direct orchestrator callers may bypass startup validation. Never clamp invalid
        // configuration into a different execution policy or treat zero as unbounded.
        AgentOptions.ValidateRawPlanLimits(maxSteps, maxEntries, maxCharacters);
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Steps?.Count > maxSteps)
            throw Exceeded(nameof(AgentOptions.MaxRawPlanSteps), maxSteps);

        var budget = new Budget(maxEntries, maxCharacters);
        budget.AddCollection(plan.Steps);
        budget.AddCollection(plan.Modules);
        budget.AddString(plan.Goal);
        budget.AddString(plan.Summary);
        budget.AddStrings(plan.Assumptions);
        budget.AddStrings(plan.Risks);
        if (plan.Modules is not null)
        {
            foreach (var module in plan.Modules)
            {
                if (module is null) continue;
                budget.AddString(module.Name);
                budget.AddString(module.RootPath);
                budget.AddStrings(module.Dependencies);
                budget.AddStrings(module.Owners);
            }
        }
        if (plan.Steps is not null)
        {
            foreach (var step in plan.Steps)
            {
                // Count null slots, but leave malformed authority rejection to the existing
                // whole-graph validator. Optional null metadata is neither rewritten nor cloned.
                if (step is null) continue;
                budget.AddString(step.Id);
                budget.AddString(step.Title);
                budget.AddString(step.Description);
                budget.AddString(step.Module);
                budget.AddString(step.RequiredRole);
                budget.AddStrings(step.Dependencies);
                budget.AddStrings(step.TargetFiles);
                budget.AddStrings(step.AllowedPaths);
                budget.AddStrings(step.AcceptanceCriteria);
            }
        }
    }

    private static InvalidOperationException Exceeded(string limit, int maximum) =>
        new($"TaskPlan exceeds Agent:{limit} ({maximum}).");

    private struct Budget
    {
        private readonly int _maxEntries;
        private readonly int _maxCharacters;
        private int _remainingEntries;
        private int _remainingCharacters;

        public Budget(int maxEntries, int maxCharacters)
        {
            _maxEntries = _remainingEntries = maxEntries;
            _maxCharacters = _remainingCharacters = maxCharacters;
        }

        public void AddCollection<T>(List<T>? values)
        {
            var count = values?.Count ?? 0;
            if (count > _remainingEntries)
                throw Exceeded(nameof(AgentOptions.MaxRawPlanCollectionEntries), _maxEntries);
            _remainingEntries -= count;
        }

        public void AddString(string? value)
        {
            var count = value?.Length ?? 0;
            if (count > _remainingCharacters)
                throw Exceeded(nameof(AgentOptions.MaxRawPlanCharacters), _maxCharacters);
            _remainingCharacters -= count;
        }

        public void AddStrings(List<string>? values)
        {
            // Charge the complete list before traversing it. Repeated references still
            // consume slots and characters on every occurrence; no overflowing total sum.
            AddCollection(values);
            if (values is null) return;
            foreach (var value in values) AddString(value);
        }
    }
}
