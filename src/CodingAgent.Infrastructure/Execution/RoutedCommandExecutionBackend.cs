using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>Git 管理命令保留在宿主机；仅 dotnet 构建链按配置路由到隔离后端。</summary>
public sealed class RoutedCommandExecutionBackend(
    AgentExecutionOptions execution,
    HostCommandExecutionBackend host,
    DockerCommandExecutionBackend docker) : ICommandExecutionBackend, IExecutionSandboxLifecycle
{
    public string Name => execution.Backend.Equals("Docker", StringComparison.OrdinalIgnoreCase)
        ? "Docker (dotnet) + Host (git)"
        : execution.Backend.Equals("Host", StringComparison.OrdinalIgnoreCase)
            ? "Host"
            : $"Invalid ({execution.Backend})";

    public bool IsIsolated(string executable) =>
        executable.Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
        execution.Backend.Equals("Docker", StringComparison.OrdinalIgnoreCase);

    public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
    {
        var executable = Path.GetFileNameWithoutExtension(command.FileName);
        if (!executable.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return host.ExecuteAsync(command, cancellationToken);
        if (execution.Backend.Equals("Docker", StringComparison.OrdinalIgnoreCase))
            return docker.ExecuteAsync(command, cancellationToken);
        if (execution.Backend.Equals("Host", StringComparison.OrdinalIgnoreCase))
            return host.ExecuteAsync(command, cancellationToken);
        return Task.FromResult(new CommandResult
        {
            Status = CommandExecutionStatus.Rejected,
            FileName = executable,
            Arguments = CommandDisplay.FormatRejectedArguments(command.Arguments),
            StandardError = $"不支持的 AgentExecution:Backend: {execution.Backend}"
        });
    }


    public Task<CommandDispatchReconciliation> ReconcileAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken)
    {
        var executable = Path.GetFileNameWithoutExtension(command.FileName);
        return executable.Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
               execution.Backend.Equals("Docker", StringComparison.OrdinalIgnoreCase)
            ? docker.ReconcileAsync(command, externalExecutionIdentity, cancellationToken)
            : Task.FromResult(new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.Unsupported,
                ErrorCode = "backend-reconciliation-unsupported"
            });
    }

    public Task CleanupExternalExecutionAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken)
    {
        var executable = Path.GetFileNameWithoutExtension(command.FileName);
        return executable.Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
               execution.Backend.Equals("Docker", StringComparison.OrdinalIgnoreCase)
            ? docker.CleanupExternalExecutionAsync(command, externalExecutionIdentity, cancellationToken)
            : Task.CompletedTask;
    }

    public Task CleanupWorkspaceAsync(string workspacePath, CancellationToken cancellationToken) =>
        execution.Backend.Equals("Docker", StringComparison.OrdinalIgnoreCase)
            ? docker.CleanupWorkspaceAsync(workspacePath, cancellationToken)
            : Task.CompletedTask;
}
