using System.Diagnostics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.CommitRetentionRecovery;

internal interface ICommitRetentionRecoveryGit
{
    Task<string?> GetRepositoryRootAsync(string repositoryPath, CancellationToken cancellationToken);
    Task<bool> ValidateRepositorySafetyAsync(string repositoryRoot, CancellationToken cancellationToken);
    Task<GitReferenceInspectionResult> InspectReferenceAsync(
        string repositoryRoot,
        string referenceName,
        CancellationToken cancellationToken);
    Task<GitReferenceUpdateResult> DeleteReferenceIfMatchesAsync(
        string repositoryRoot,
        string referenceName,
        string expectedObjectId,
        CancellationToken cancellationToken);
}

internal sealed class CommitRetentionRecoveryGit(IGitTool git) : ICommitRetentionRecoveryGit
{
    internal static ICommitRetentionRecoveryGit CreateProduction(string repositoryRoot) =>
        new CommitRetentionRecoveryGit(
            new GitTool(new CommitRetentionRecoveryGitShell(repositoryRoot)));

    public Task<string?> GetRepositoryRootAsync(
        string repositoryPath,
        CancellationToken cancellationToken) =>
        git.GetRepositoryRootAsync(repositoryPath, cancellationToken);

    public async Task<bool> ValidateRepositorySafetyAsync(
        string repositoryRoot,
        CancellationToken cancellationToken) =>
        (await git.ValidateRepositorySafetyAsync(repositoryRoot, cancellationToken)).IsSuccess;

    public Task<GitReferenceInspectionResult> InspectReferenceAsync(
        string repositoryRoot,
        string referenceName,
        CancellationToken cancellationToken) =>
        git.InspectReferenceAsync(repositoryRoot, referenceName, cancellationToken);

    public Task<GitReferenceUpdateResult> DeleteReferenceIfMatchesAsync(
        string repositoryRoot,
        string referenceName,
        string expectedObjectId,
        CancellationToken cancellationToken) =>
        git.DeleteReferenceIfMatchesAsync(
            repositoryRoot,
            referenceName,
            expectedObjectId,
            cancellationToken);
}

/// <summary>
/// Executes only the fixed, non-shell Git verbs needed by repository safety inspection and the
/// compare-delete primitive. The production operator is expected to run this executable inside its
/// protected recovery container with only the approved repository mounted.
/// </summary>
internal sealed class CommitRetentionRecoveryGitShell : IShellTool
{
    private static readonly HashSet<string> AllowedVerbs = new(StringComparer.Ordinal)
    {
        "rev-parse",
        "ls-tree",
        "grep",
        "show-ref",
        "update-ref"
    };

    private readonly string _repositoryRoot;

    internal CommitRetentionRecoveryGitShell(string repositoryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        _repositoryRoot = NormalizePath(repositoryRoot);
    }

    public async Task<CommandResult> ExecuteAsync(
        ShellCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var startedAt = Stopwatch.GetTimestamp();
        if (!IsAuthorized(command))
            return Result(CommandExecutionStatus.Rejected, command, null, string.Empty,
                "Commit-retention recovery rejected a Git command outside its reviewed surface.",
                Stopwatch.GetElapsedTime(startedAt));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(command.Timeout ?? TimeSpan.FromSeconds(60));
        try
        {
            using var process = new Process { StartInfo = CreateStartInfo(command) };
            if (!process.Start())
                return Result(CommandExecutionStatus.Failed, command, null, string.Empty,
                    "Git process did not start.", Stopwatch.GetElapsedTime(startedAt));

            // Keep draining both redirected pipes independently of command cancellation. On timeout or
            // cancellation the process tree is killed first, then EOF closes the readers before returning.
            var stdoutTask = ReadBoundedAsync(process.StandardOutput, CancellationToken.None);
            var stderrTask = ReadBoundedAsync(process.StandardError, CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                await KillAndDrainAsync(process, stdoutTask, stderrTask);
                var status = cancellationToken.IsCancellationRequested
                    ? CommandExecutionStatus.Cancelled
                    : CommandExecutionStatus.TimedOut;
                return Result(status, command, null, string.Empty,
                    status == CommandExecutionStatus.Cancelled
                        ? "Git command cancelled."
                        : "Git command timed out.",
                    Stopwatch.GetElapsedTime(startedAt));
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (stdout.Truncated || stderr.Truncated)
                return Result(CommandExecutionStatus.Failed, command, process.ExitCode, string.Empty,
                    "Git command output exceeded the recovery bound.",
                    Stopwatch.GetElapsedTime(startedAt));

            return Result(
                process.ExitCode == 0 ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed,
                command,
                process.ExitCode,
                stdout.Value,
                stderr.Value,
                Stopwatch.GetElapsedTime(startedAt));
        }
        catch (OperationCanceledException)
        {
            return Result(CommandExecutionStatus.Cancelled, command, null, string.Empty,
                "Git command cancelled.", Stopwatch.GetElapsedTime(startedAt));
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            return Result(CommandExecutionStatus.Failed, command, null, string.Empty,
                "Git command launch failed.", Stopwatch.GetElapsedTime(startedAt));
        }
    }

    private bool IsAuthorized(ShellCommand command)
    {
        if (!string.Equals(command.FileName, "git", StringComparison.Ordinal) ||
            !command.ClearInheritedEnvironment ||
            command.Arguments.Count == 0 ||
            !AllowedVerbs.Contains(command.Arguments[0]) ||
            !PathEquals(command.WorkingDirectory, _repositoryRoot) ||
            command.Arguments.Any(argument => argument.IndexOfAny(['\0', '\r', '\n']) >= 0))
        {
            return false;
        }

        return command.Arguments[0] switch
        {
            "rev-parse" => command.Arguments.Count == 2 &&
                command.Arguments[1] is "--show-toplevel" or "--git-common-dir",
            "ls-tree" => command.Arguments.Count == 6 &&
                command.Arguments[1] == "-z" && command.Arguments[2] == "--name-only" &&
                command.Arguments[3] == "HEAD" && command.Arguments[4] == "--",
            "grep" => command.Arguments.Count == 9 &&
                command.Arguments[1] == "-I" && command.Arguments[2] == "-n" &&
                command.Arguments[3] == "-E" && command.Arguments[5] == "HEAD" &&
                command.Arguments[6] == "--",
            "show-ref" => command.Arguments.Count == 4 &&
                command.Arguments[1] == "--verify" &&
                command.Arguments[2] is "--quiet" or "--hash",
            "update-ref" => command.Arguments.Count == 4 && command.Arguments[1] == "-d",
            _ => false
        };
    }

    private static ProcessStartInfo CreateStartInfo(ShellCommand command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName,
            WorkingDirectory = command.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in command.Arguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        if (command.EnvironmentVariables is not null)
        {
            foreach (var pair in command.EnvironmentVariables)
            {
                if (pair.Value is not null)
                    startInfo.Environment[pair.Key] = pair.Value;
            }
        }
        return startInfo;
    }

    private static async Task<BoundedText> ReadBoundedAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var value = new System.Text.StringBuilder();
        var truncated = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                return new(value.ToString(), truncated);

            var remaining = CommitRetentionRecoveryProtocol.MaximumGitOutputCharacters - value.Length;
            if (remaining <= 0)
            {
                truncated = true;
                continue;
            }

            var append = Math.Min(read, remaining);
            value.Append(buffer, 0, append);
            if (append != read)
                truncated = true;
        }
    }

    private static CommandResult Result(
        CommandExecutionStatus status,
        ShellCommand command,
        int? exitCode,
        string stdout,
        string stderr,
        TimeSpan duration) => new()
        {
            Status = status,
            FileName = command.FileName,
            Arguments = string.Join(' ', command.Arguments),
            ExitCode = exitCode,
            StandardOutput = stdout,
            StandardError = stderr,
            Duration = duration
        };

    private static async Task KillAndDrainAsync(
        Process process,
        Task<BoundedText> stdoutTask,
        Task<BoundedText> stderrTask)
    {
        TryKill(process);
        try
        {
            await process.WaitForExitAsync(CancellationToken.None);
        }
        finally
        {
            // Task.WhenAll does not complete until both readers finish, even when either reader faults.
            // This ensures redirected pipes and their tasks cannot outlive the disposed Process instance.
            await Task.WhenAll(stdoutTask, stderrTask);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            NormalizePath(left),
            NormalizePath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed record BoundedText(string Value, bool Truncated);
}
