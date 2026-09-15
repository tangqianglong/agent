using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>
/// Does not invoke a command shell. Every request must pass the shared hard-policy evaluator before
/// backend dispatch, reconciliation, or external-execution cleanup.
/// </summary>
public sealed class ShellTool : IShellTool
{
    private readonly ICommandExecutionBackend _backend;
    private readonly ICommandHardPolicyEvaluator _hardPolicyEvaluator;

    /// <summary>Canonical constructor used by application DI to share one hard-policy evaluator.</summary>
    public ShellTool(
        ICommandExecutionBackend backend,
        ICommandHardPolicyEvaluator hardPolicyEvaluator)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(hardPolicyEvaluator);
        _backend = backend;
        _hardPolicyEvaluator = hardPolicyEvaluator;
    }

    // Compatibility for direct callers that provide the canonical project path validator.
    public ShellTool(
        AgentSecurityOptions security,
        AgentOptions options,
        ICommandExecutionBackend backend,
        IProjectPathValidator pathValidator)
        : this(
            backend,
            CreateHardPolicyEvaluator(security, options, backend, pathValidator))
    {
    }

    public ShellTool(AgentSecurityOptions security, AgentOptions options, ICommandExecutionBackend backend)
        : this(security, options, backend, new ProjectPathValidator(security))
    {
    }

    // Compatibility for isolated unit tests and local embedders.
    public ShellTool(AgentSecurityOptions security, AgentOptions options)
        : this(security, options, new HostCommandExecutionBackend(options))
    {
    }

    public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
    {
        var evaluation = _hardPolicyEvaluator.Evaluate(command);
        if (evaluation.Disposition == CommandHardPolicyDisposition.Deny)
            return Task.FromResult(Rejected(command, evaluation));
        return _backend.ExecuteAsync(RequireNormalizedCommand(evaluation), cancellationToken);
    }

    public Task<CommandDispatchReconciliation> ReconcileAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken)
    {
        var evaluation = _hardPolicyEvaluator.Evaluate(command);
        if (evaluation.Disposition == CommandHardPolicyDisposition.Deny)
        {
            return Task.FromResult(new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.IdentityConflict,
                ErrorCode = "command-policy-rejected"
            });
        }

        return _backend.ReconcileAsync(
            RequireNormalizedCommand(evaluation),
            externalExecutionIdentity,
            cancellationToken);
    }

    public Task CleanupExternalExecutionAsync(
        ShellCommand command,
        string externalExecutionIdentity,
        CancellationToken cancellationToken)
    {
        var evaluation = _hardPolicyEvaluator.Evaluate(command);
        if (evaluation.Disposition == CommandHardPolicyDisposition.Deny)
        {
            throw new InvalidOperationException(
                "Cannot clean up an external execution for a command rejected by policy.");
        }

        return _backend.CleanupExternalExecutionAsync(
            RequireNormalizedCommand(evaluation),
            externalExecutionIdentity,
            cancellationToken);
    }

    private static ICommandHardPolicyEvaluator CreateHardPolicyEvaluator(
        AgentSecurityOptions security,
        AgentOptions options,
        ICommandExecutionBackend backend,
        IProjectPathValidator pathValidator)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(pathValidator);
        return new CommandHardPolicyEvaluator(security, backend, pathValidator);
    }

    private static ShellCommand RequireNormalizedCommand(CommandHardPolicyEvaluation evaluation)
    {
        if (evaluation.PolicySchemaVersion != CommandHardPolicyContract.CurrentSchemaVersion ||
            evaluation.Disposition != CommandHardPolicyDisposition.Pass ||
            evaluation.NormalizedCommand is null)
        {
            throw new InvalidOperationException("Command hard-policy evaluator returned an invalid pass result.");
        }

        return evaluation.NormalizedCommand;
    }

    private static CommandResult Rejected(
        ShellCommand command,
        CommandHardPolicyEvaluation evaluation)
    {
        var rawFileName = command.FileName?.Trim() ?? string.Empty;
        var executable = Path.GetFileNameWithoutExtension(rawFileName);
        var arguments = CanRenderRejectedArguments(evaluation.ReasonCode)
            ? CommandDisplay.FormatRejectedArguments(command.Arguments)
            : string.Empty;
        return new CommandResult
        {
            Status = CommandExecutionStatus.Rejected,
            FileName = executable,
            Arguments = arguments,
            StandardError = evaluation.SafeRejectionMessage ?? "Command rejected by hard policy."
        };
    }

    private static bool CanRenderRejectedArguments(string reasonCode) =>
        reasonCode is
            CommandHardPolicyReasonCodes.ExecutableNameRejected or
            CommandHardPolicyReasonCodes.CapabilityRejected or
            CommandHardPolicyReasonCodes.IsolationRequired or
            CommandHardPolicyReasonCodes.ArgumentRejected or
            CommandHardPolicyReasonCodes.EnvironmentRejected or
            CommandHardPolicyReasonCodes.ArgumentPathRejected or
            CommandHardPolicyReasonCodes.WorkingDirectoryRejected;
}
