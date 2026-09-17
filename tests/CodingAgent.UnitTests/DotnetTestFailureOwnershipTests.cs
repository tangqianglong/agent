using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DotnetTestFailureOwnershipTests
{
    private static readonly DurableOperationContext Operation = new(
        "validation/failure-ownership", "test", "failure-ownership-workspace",
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Guid.Parse("22222222-2222-2222-2222-222222222222"));

    public static IEnumerable<object[]> FailureCases()
    {
        foreach (var durable in new[] { false, true })
        foreach (var reuse in new[] { false, true })
        foreach (var kind in new[] { "failed", "timeout", "cancelled", "rejected", "skipped", "contradictory" })
            yield return new object[] { durable, reuse, kind };
    }

    [Theory]
    [MemberData(nameof(FailureCases))]
    public async Task LaterDispatchCannotRewriteFirstAdmittedFailure(bool durable, bool reuse, string kind)
    {
        using var projects = new OwnedProjects();
        var first = Failure(kind);
        var expectedStatus = kind == "contradictory" ? CommandExecutionStatus.Failed : first.Status;
        var expectedExit = first.ExitCode;
        var execution = new RecordingExecution(index =>
        {
            if (index == 0) return first;
            // This is after the previous result was admitted, not a concurrent property-read race.
            Overwrite(first, Success(index));
            return reuse ? first : Success(index);
        });

        var aggregate = await Run(execution, projects.Root, durable);

        Assert.Equal(CommandExecutionStatus.Succeeded, first.Status);
        Assert.Equal(0, first.ExitCode);
        Assert.False(aggregate.IsSuccess);
        Assert.Equal(expectedStatus, aggregate.Status);
        Assert.Equal(expectedExit, aggregate.ExitCode);
        Assert.Equal(6, aggregate.TotalTests);
        Assert.Equal(5, aggregate.PassedTests);
        Assert.Equal(1, aggregate.FailedTests);
        Assert.Equal(0, aggregate.SkippedTests);
        Assert.Equal(TimeSpan.FromTicks(30), aggregate.Duration);
        Assert.Contains("first-observed-failure", aggregate.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("first-observed-error", aggregate.StandardError, StringComparison.Ordinal);
        if (kind == "contradictory")
            Assert.Contains("summary reports failed tests", aggregate.StandardError, StringComparison.Ordinal);
        AssertDispatch(execution, durable, 3);
        Assert.Equal("dotnet", aggregate.FileName);
        Assert.Equal("test (3 projects)", aggregate.Arguments);
        // The final returned aggregate is independent of every backend-owned object, too.
        Overwrite(first, Failure("rejected"));
        Assert.Equal(expectedStatus, aggregate.Status);
        Assert.Equal(expectedExit, aggregate.ExitCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HealthyProjectsRemainSuccessfulWithFreshOrReusedResults(bool durable, bool reuse)
    {
        using var projects = new OwnedProjects();
        var shared = Success(0);
        var execution = new RecordingExecution(index =>
        {
            Overwrite(shared, Success(index));
            return reuse ? shared : Success(index);
        });
        var aggregate = await Run(execution, projects.Root, durable);
        Assert.True(aggregate.IsSuccess);
        Assert.Equal(0, aggregate.ExitCode);
        Assert.Equal(6, aggregate.TotalTests);
        Assert.Equal(6, aggregate.PassedTests);
        Assert.Equal(0, aggregate.FailedTests);
        Assert.Equal(0, aggregate.SkippedTests);
        Assert.Equal(TimeSpan.FromTicks(30), aggregate.Duration);
        AssertDispatch(execution, durable, 3);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task StableFirstFailureKeepsPrecedenceAndMissingExit(bool durable, int firstIndex)
    {
        using var projects = new OwnedProjects();
        var execution = new RecordingExecution(index => index < firstIndex ? Success(index)
            : Failure(index == firstIndex ? "timeout" : "failed"));
        var aggregate = await Run(execution, projects.Root, durable);
        Assert.Equal(CommandExecutionStatus.TimedOut, aggregate.Status);
        Assert.Null(aggregate.ExitCode);
        Assert.False(aggregate.IsSuccess);
        Assert.Equal(6, aggregate.TotalTests);
        Assert.Equal(3 - firstIndex, aggregate.FailedTests);
        AssertDispatch(execution, durable, 3);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OverflowCannotResurrectMutatedFirstFailureOrDispatchRemainingProject(bool durable, bool reuse)
    {
        using var projects = new OwnedProjects();
        var first = Failure("timeout");
        first.Duration = TimeSpan.MaxValue;
        var execution = new RecordingExecution(index =>
        {
            if (index == 0) return first;
            Overwrite(first, Success(index));
            return reuse ? first : Success(index);
        });
        var aggregate = await Run(execution, projects.Root, durable);
        Assert.Equal(CommandExecutionStatus.TimedOut, aggregate.Status);
        Assert.Null(aggregate.ExitCode);
        Assert.False(aggregate.IsSuccess);
        Assert.Null(aggregate.TotalTests);
        Assert.Null(aggregate.PassedTests);
        Assert.Null(aggregate.FailedTests);
        Assert.Null(aggregate.SkippedTests);
        Assert.Equal(TimeSpan.MaxValue, aggregate.Duration);
        Assert.Contains("numeric overflow", aggregate.StandardError, StringComparison.Ordinal);
        Assert.Contains("first-observed-failure", aggregate.StandardOutput, StringComparison.Ordinal);
        AssertDispatch(execution, durable, 2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LaterDispatchExceptionStillPropagatesUnchanged(bool durable, bool cancellation)
    {
        using var projects = new OwnedProjects();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Exception expected = cancellation ? new OperationCanceledException(canceled.Token)
            : new InvalidOperationException("synthetic later-dispatch failure");
        var execution = new RecordingExecution(index => index == 0 ? Failure("failed") : throw expected);
        var actual = await Record.ExceptionAsync(() => Run(execution, projects.Root, durable));
        Assert.Same(expected, actual);
        AssertDispatch(execution, durable, 2);
    }

    private static CommandResult Success(int index) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        ExitCode = 0,
        StandardOutput = $"project-{index}: Passed! - Failed: 0, Passed: 2, Skipped: 0, Total: 2",
        Duration = TimeSpan.FromTicks(10)
    };

    private static CommandResult Failure(string kind) => new()
    {
        Status = kind switch
        {
            "timeout" => CommandExecutionStatus.TimedOut,
            "cancelled" => CommandExecutionStatus.Cancelled,
            "rejected" => CommandExecutionStatus.Rejected,
            "skipped" => CommandExecutionStatus.Skipped,
            "contradictory" => CommandExecutionStatus.Succeeded,
            _ => CommandExecutionStatus.Failed
        },
        ExitCode = kind switch { "failed" => 17, "rejected" => 23, "contradictory" => 0, _ => null },
        StandardOutput = "first-observed-failure: Failed! - Failed: 1, Passed: 1, Skipped: 0, Total: 2",
        StandardError = "first-observed-error",
        Duration = TimeSpan.FromTicks(10)
    };

    private static void Overwrite(CommandResult destination, CommandResult source)
    {
        destination.Status = source.Status;
        destination.ExitCode = source.ExitCode;
        destination.StandardOutput = source.StandardOutput;
        destination.StandardError = source.StandardError;
        destination.Duration = source.Duration;
        destination.TotalTests = source.TotalTests;
        destination.PassedTests = source.PassedTests;
        destination.FailedTests = source.FailedTests;
        destination.SkippedTests = source.SkippedTests;
    }

    private static Task<CommandResult> Run(RecordingExecution execution, string root, bool durable)
    {
        var tool = durable ? new DotnetTool(execution, execution, execution) : new DotnetTool(execution);
        return durable ? tool.TestAsync(root, Operation, CancellationToken.None)
            : tool.TestAsync(root, CancellationToken.None);
    }

    private static void AssertDispatch(RecordingExecution execution, bool durable, int count)
    {
        Assert.Equal(count, execution.Commands.Count);
        Assert.Equal(durable ? count : 0, execution.Requests.Count);
        Assert.Equal(durable ? 0 : count, execution.ShellCalls);
        Assert.Equal(durable ? count : 0, execution.FingerprintCalls);
        for (var index = 0; index < count; index++)
            Assert.Equal(new[] { "test", $"Project{index}.csproj", "--nologo" }, execution.Commands[index].Arguments);
        Assert.Equal(count, execution.Commands.Select(command => command.Arguments[1]).Distinct().Count());
        Assert.All(execution.Requests, request =>
        {
            Assert.Equal(Operation.NodeKey, request.Context.NodeKey);
            Assert.Equal(Operation.WorkspaceId, request.Context.WorkspaceId);
            Assert.Equal(Operation.WorkspaceGeneration, request.Context.WorkspaceGeneration);
            Assert.Matches("^test/project/[0-9a-f]{64}$", request.Context.ActionKey);
            Assert.Equal(DurableReplayClass.Never, request.ReplayClass);
            Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
        });
        Assert.Equal(execution.Requests.Count,
            execution.Requests.Select(request => request.Context.ActionKey).Distinct().Count());
    }

    private sealed class RecordingExecution(Func<int, CommandResult> next)
        : IShellTool, IDurableCommandExecutor, IWorkspaceFingerprintProvider
    {
        public List<ShellCommand> Commands { get; } = [];
        public List<DurableCommandRequest> Requests { get; } = [];
        public int ShellCalls { get; private set; }
        public int FingerprintCalls { get; private set; }
        private Task<CommandResult> Dispatch(ShellCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(next(Commands.Count - 1));
        }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken token)
        {
            ShellCalls++;
            return Dispatch(command);
        }
        public Task<CommandResult> ExecuteAsync(DurableCommandRequest request,
            IDurableCommandDispatcher dispatcher, CancellationToken token)
        {
            Requests.Add(request);
            return Dispatch(request.Command);
        }
        public Task<string> ComputeAsync(string root, CancellationToken token)
        {
            FingerprintCalls++;
            return Task.FromResult(new string('a', 64));
        }
    }

    private sealed class OwnedProjects : IDisposable
    {
        // Reuse the existing fixture parent; never touch a user project or launch a test subprocess.
        private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(),
            "coding-agent-dotnet-durability-tests"));
        public string Root { get; }
        public OwnedProjects()
        {
            Root = Path.Combine(_parent, "ownership-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            for (var index = 0; index < 3; index++)
                File.WriteAllText(Path.Combine(Root, $"Project{index}.csproj"),
                    "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        }
        public void Dispose()
        {
            var resolved = Path.GetFullPath(Root);
            if (!resolved.StartsWith(_parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(resolved), _parent, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the owned fixture directory.");
            // Only the three known fixture files are removed; no recursive deletion or traversal.
            for (var index = 0; index < 3; index++)
                File.Delete(Path.Combine(resolved, $"Project{index}.csproj"));
            Directory.Delete(resolved, recursive: false);
        }
    }
}
