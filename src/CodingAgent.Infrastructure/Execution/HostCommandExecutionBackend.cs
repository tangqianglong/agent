using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Execution;

public sealed class HostCommandExecutionBackend : ICommandExecutionBackend
{
    private readonly IProcessRunner _runner;
    private readonly IHostExecutableIdentityProvider _executableIdentityProvider;

    public HostCommandExecutionBackend(AgentOptions options)
        : this(options, new AgentExecutionOptions())
    {
    }

    public HostCommandExecutionBackend(AgentOptions options, AgentExecutionOptions executionOptions)
        : this(new ProcessRunner(options), new HostExecutableIdentityProvider(executionOptions))
    {
    }

    internal HostCommandExecutionBackend(
        IProcessRunner runner,
        IHostExecutableIdentityProvider executableIdentityProvider)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _executableIdentityProvider = executableIdentityProvider ??
                                      throw new ArgumentNullException(nameof(executableIdentityProvider));
    }

    public string Name => "Host";
    public bool IsIsolated(string executable) => false;

    public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var executable = _executableIdentityProvider.ResolveAndVerify(command.FileName);
        return _runner.RunAsync(
            new ProcessInvocation(
                executable.Path,
                command.Arguments,
                command.WorkingDirectory,
                command.EnvironmentVariables,
                command.ClearInheritedEnvironment,
                // Git output can authorize recovery or mutation. A caller cannot opt out of
                // completeness, even when the routed backend isolates dotnet in Docker.
                RequireCompleteOutput: executable.ExecutableName.Equals("git", StringComparison.OrdinalIgnoreCase),
                RequireUtf8Output: executable.ExecutableName.Equals("git", StringComparison.OrdinalIgnoreCase)),
            command,
            cleanup: null,
            cancellationToken);
    }
}
