namespace CodingAgent.Domain.Models;

/// <summary>PlannerAgent 生成的、可由调度器执行的任务计划。</summary>
public sealed class TaskPlan
{
    public string Goal { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<string> Assumptions { get; set; } = [];
    public List<string> Risks { get; set; } = [];
    public List<ProjectModule> Modules { get; set; } = [];
    public List<TaskStep> Steps { get; set; } = [];
}

/// <summary>代码库中的逻辑模块，用于多人/多 Agent 的职责边界。</summary>
public sealed class ProjectModule
{
    public string Name { get; set; } = string.Empty;
    public string RootPath { get; set; } = string.Empty;
    public List<string> Dependencies { get; set; } = [];
    public List<string> Owners { get; set; } = [];
}

/// <summary>可独立分配、审核和验证的最小开发工作项。</summary>
public sealed class TaskStep
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Module { get; set; } = string.Empty;
    public string RequiredRole { get; set; } = "Developer";
    public List<string> Dependencies { get; set; } = [];
    public List<string> TargetFiles { get; set; } = [];
    public List<string> AllowedPaths { get; set; } = [];
    public List<string> AcceptanceCriteria { get; set; } = [];
    public WorkItemStatus Status { get; set; } = WorkItemStatus.Pending;
}
