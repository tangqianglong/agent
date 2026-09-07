using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Execution;

/// <summary>执行已通过 ShellTool 策略校验的进程。实现必须继续使用 ArgumentList，禁止拼接 shell 命令。</summary>
public interface ICommandExecutionBackend
{
    string Name { get; }
    bool IsIsolated(string executable);
    Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken);

    Task<CommandDispatchReconciliation> ReconcileAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken) =>
        Task.FromResult(new CommandDispatchReconciliation
        {
            Status = CommandDispatchReconciliationStatus.Unsupported,
            ErrorCode = "backend-reconciliation-unsupported"
        });

    Task CleanupExternalExecutionAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken) => Task.CompletedTask;
}

public interface IExecutionSandboxLifecycle
{
    Task CleanupWorkspaceAsync(string workspacePath, CancellationToken cancellationToken);
}
