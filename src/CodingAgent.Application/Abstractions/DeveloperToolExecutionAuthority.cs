using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

// Tool execution owns only the authority it consumes, not the prompt/history graph.
// Never expose this owned index or scope through DeveloperToolSession.Context.
internal sealed class DeveloperToolExecutionAuthority
{
    private DeveloperToolExecutionAuthority(DeveloperContext context)
    {
        WorkItemId = context.WorkItem.Id;
        AuthorRole = context.WorkItem.RequiredRole;
        AllowedPaths = context.WorkItem.AllowedPaths?.ToArray()!;
        ProjectIndex = OrchestrationProjectIndexSnapshot.Capture(context.ProjectIndex);
        // This record contains only get-only scalar/string identity values.
        CommandWorkspace = context.CommandWorkspace;
    }

    internal string WorkItemId { get; }
    internal string AuthorRole { get; }
    internal IReadOnlyList<string> AllowedPaths { get; }
    internal ProjectIndex ProjectIndex { get; }
    internal DeveloperCommandWorkspaceContext? CommandWorkspace { get; }

    internal static DeveloperToolExecutionAuthority Capture(DeveloperContext context) => new(context);
}
