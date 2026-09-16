using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Orchestration;

/// <summary>
/// Detaches the normalized plan graph from agent-owned DTOs. Only the orchestrator retains
/// its canonical copy; each agent invocation gets a fresh view, including all nested lists.
/// This is not an atomic snapshot against concurrent mutation by the producer.
/// </summary>
internal static class OrchestrationPlanSnapshot
{
    public static TaskPlan Capture(TaskPlan plan) => new()
    {
        Goal = plan.Goal,
        Summary = plan.Summary,
        Assumptions = Copy(plan.Assumptions),
        Risks = Copy(plan.Risks),
        Modules = plan.Modules?.Select(module => module is null ? null! : new ProjectModule
        {
            Name = module.Name,
            RootPath = module.RootPath,
            Dependencies = Copy(module.Dependencies),
            Owners = Copy(module.Owners)
        }).ToList()!,
        Steps = plan.Steps.Select(CaptureStep).ToList()
    };

    public static (TaskPlan Plan, TaskStep WorkItem) CreateAgentView(TaskPlan plan, TaskStep step)
    {
        var view = Capture(plan);
        var stepIndex = plan.Steps.FindIndex(candidate => ReferenceEquals(candidate, step));
        // Ordinary work items retain their identity within the detached graph. Synthetic
        // build-repair work items are deliberately not inserted into the original plan.
        return (view, stepIndex >= 0 ? view.Steps[stepIndex] : CaptureStep(step));
    }

    private static TaskStep CaptureStep(TaskStep step) => new()
    {
        Id = step.Id,
        Title = step.Title,
        Description = step.Description,
        Module = step.Module,
        RequiredRole = step.RequiredRole,
        Dependencies = Copy(step.Dependencies),
        TargetFiles = Copy(step.TargetFiles),
        AllowedPaths = Copy(step.AllowedPaths),
        AcceptanceCriteria = Copy(step.AcceptanceCriteria),
        Status = step.Status
    };

    // Do not launder malformed authority lists into empty/default scopes or rewrite optional
    // null metadata. Existing validation still rejects invalid authority before adoption.
    private static List<string> Copy(List<string> values) => values?.ToList()!;
}
