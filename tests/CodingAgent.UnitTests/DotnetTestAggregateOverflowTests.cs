using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DotnetTestAggregateOverflowTests
{
    private static readonly DurableOperationContext Operation = new(
        "validation/aggregate", "test", "aggregate-workspace",
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Guid.Parse("22222222-2222-2222-2222-222222222222"));

    [Theory]
    [InlineData("total", false)]
    [InlineData("total", true)]
    [InlineData("passed", false)]
    [InlineData("passed", true)]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    [InlineData("skipped", false)]
    [InlineData("skipped", true)]
    public async Task CounterOverflow_ReturnsRejectedAggregate_WithoutDispatchingLaterProjects(string field, bool durable)
    {
        using var fixture = new OwnedProjects();
        var execution = new RecordingExecution(i => Result(i, field, i == 0 ? int.MaxValue : 1));
        var sut = CreateTool(execution, durable);
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await Run(sut, fixture.Root, durable));
        Assert.Null(error);
        AssertRejected(result!, TimeSpan.FromTicks(10));
        Assert.Equal(2, execution.Dispatched.Count);
        Assert.Contains("project-0", result!.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("project-1", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("project-2", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal("dotnet", result.FileName);
        Assert.Equal("test (3 projects)", result.Arguments);
        Assert.All(execution.Dispatched, command => Assert.Equal("test", command.Arguments[0]));
        if (durable) AssertDurableRequests(execution.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurationOverflow_ReturnsRejectedAggregate_WithOnlyAcceptedPrefixDuration(bool durable)
    {
        using var fixture = new OwnedProjects();
        var execution = new RecordingExecution(i => Result(i, ticks: i == 0 ? long.MaxValue : 1));
        var sut = CreateTool(execution, durable);
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await Run(sut, fixture.Root, durable));
        Assert.Null(error);
        AssertRejected(result!, TimeSpan.MaxValue);
        Assert.Equal(2, execution.Dispatched.Count);
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Failed, 0)]
    [InlineData(CommandExecutionStatus.Failed, 1)]
    [InlineData(CommandExecutionStatus.TimedOut, 0)]
    [InlineData(CommandExecutionStatus.TimedOut, 1)]
    [InlineData(CommandExecutionStatus.Cancelled, 0)]
    [InlineData(CommandExecutionStatus.Cancelled, 1)]
    public async Task Rejection_DoesNotReplaceFirstProcessFailure(CommandExecutionStatus status, int failedIndex)
    {
        using var fixture = new OwnedProjects();
        var execution = new RecordingExecution(i =>
        {
            var result = Result(i, "total", i == 0 ? int.MaxValue : 1);
            if (i == failedIndex) { result.Status = status; result.ExitCode = 17; }
            return result;
        });
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await CreateTool(execution, false).TestAsync(fixture.Root, CancellationToken.None));
        Assert.Null(error);
        AssertRejected(result!, TimeSpan.FromTicks(10), status, 17);
        Assert.Equal(2, execution.Dispatched.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(80)]
    [InlineData(512)]
    public async Task Rejection_RemainsBoundedByConstructionTimeOutputPolicy(int limit)
    {
        using var fixture = new OwnedProjects();
        var execution = new RecordingExecution(i =>
        {
            var result = Result(i, "total", i == 0 ? int.MaxValue : 1);
            result.StandardOutput = new string('x', 2_000) + result.StandardOutput;
            result.StandardError = new string('e', 2_000);
            return result;
        });
        var options = new AgentOptions { MaxCommandOutputLength = limit };
        var sut = new DotnetTool(execution, options);
        options.MaxCommandOutputLength = 10_000;
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await sut.TestAsync(fixture.Root, CancellationToken.None));
        Assert.Null(error);
        Assert.False(result!.IsSuccess);
        Assert.Equal(new int?[4], Counts(result));
        Assert.InRange(result.StandardOutput.Length, 0, limit);
        Assert.InRange(result.StandardError.Length, 0, limit);
        Assert.Equal(2, execution.Dispatched.Count);
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Succeeded)]
    [InlineData(CommandExecutionStatus.Failed)]
    [InlineData(CommandExecutionStatus.TimedOut)]
    [InlineData(CommandExecutionStatus.Cancelled)]
    public async Task OrdinaryAggregation_PreservesTotals_AndDoesNotStopOnProcessFailure(CommandExecutionStatus firstStatus)
    {
        using var fixture = new OwnedProjects();
        var execution = new RecordingExecution(i =>
        {
            var result = Result(i);
            if (i == 0) { result.Status = firstStatus; result.ExitCode = firstStatus == CommandExecutionStatus.Succeeded ? 0 : 17; }
            return result;
        });
        var result = await CreateTool(execution, false).TestAsync(fixture.Root, CancellationToken.None);
        Assert.Equal(firstStatus, result.Status);
        Assert.Equal(firstStatus == CommandExecutionStatus.Succeeded ? 0 : 17, result.ExitCode);
        Assert.Equal(new int?[] { 3, 3, 0, 0 }, Counts(result));
        Assert.Equal(TimeSpan.FromTicks(30), result.Duration);
        Assert.Equal(3, execution.Dispatched.Count);
        Assert.DoesNotContain("aggregate rejected", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExactRepresentableLimits_AreNotRejected()
    {
        using var fixture = new OwnedProjects(2);
        var execution = new RecordingExecution(i =>
        {
            var count = i == 0 ? int.MaxValue - 1 : 1;
            var result = Result(i, ticks: i == 0 ? long.MaxValue - 1 : 1);
            result.StandardOutput = $"Failed:0 Passed:{count} Skipped:0 Total:{count}";
            return result;
        });
        var result = await CreateTool(execution, false).TestAsync(fixture.Root, CancellationToken.None);
        Assert.True(result.IsSuccess);
        Assert.Equal(new int?[] { int.MaxValue, int.MaxValue, 0, 0 }, Counts(result));
        Assert.Equal(TimeSpan.MaxValue, result.Duration);
        Assert.Equal(2, execution.Dispatched.Count);
    }

    [Fact]
    public async Task CancellationBetweenProjects_IsStillCancellation_NotNumericRejection()
    {
        using var fixture = new OwnedProjects();
        using var cancellation = new CancellationTokenSource();
        var execution = new RecordingExecution(i => { cancellation.Cancel(); return Result(i); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateTool(execution, false).TestAsync(fixture.Root, cancellation.Token));
        Assert.Single(execution.Dispatched);
    }

    [Fact]
    public async Task UnrelatedDispatchException_IsNotSwallowedByNumericBoundary()
    {
        using var fixture = new OwnedProjects();
        var expected = new IOException("owned dispatch failure");
        var execution = new RecordingExecution(i => i == 1 ? throw expected : Result(i));
        var actual = await Assert.ThrowsAsync<IOException>(() =>
            CreateTool(execution, false).TestAsync(fixture.Root, CancellationToken.None));
        Assert.Same(expected, actual);
        Assert.Equal(2, execution.Dispatched.Count);
    }

    [Fact]
    public async Task DurableRequestIdentitiesStayStable_AndSimulatedReceiptsAvoidRedispatchAfterRejection()
    {
        using var fixture = new OwnedProjects();
        var execution = new RecordingExecution(i => Result(i, "total", i == 0 ? int.MaxValue : 1));
        var sut = CreateTool(execution, true);
        CommandResult? first = null, second = null;
        var error = await Record.ExceptionAsync(async () =>
        {
            first = await Run(sut, fixture.Root, true);
            second = await Run(sut, fixture.Root, true);
        });
        Assert.Null(error);
        AssertRejected(first!, TimeSpan.FromTicks(10));
        AssertRejected(second!, TimeSpan.FromTicks(10));
        Assert.Equal(2, execution.Dispatched.Count);
        Assert.Equal(2, execution.ReusedReceipts);
        Assert.Equal(4, execution.Requests.Count);
        AssertDurableRequests(execution.Requests);
        Assert.Equal(execution.Requests.Take(2).Select(r => r.Context.ActionKey), execution.Requests.Skip(2).Select(r => r.Context.ActionKey));
        Assert.Equal(2, execution.Requests.Select(r => r.Context.ActionKey).Distinct(StringComparer.Ordinal).Count());
    }

    private static void AssertRejected(CommandResult result, TimeSpan duration,
        CommandExecutionStatus status = CommandExecutionStatus.Failed, int? exitCode = null)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(status, result.Status);
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(new int?[4], Counts(result));
        Assert.Equal(duration, result.Duration);
        Assert.Contains("dotnet test aggregate rejected: numeric overflow", result.StandardError, StringComparison.Ordinal);
    }

    private static void AssertDurableRequests(IEnumerable<DurableCommandRequest> requests)
    {
        Assert.All(requests, request =>
        {
            Assert.Equal(Operation.NodeKey, request.Context.NodeKey);
            Assert.Equal(Operation.WorkspaceId, request.Context.WorkspaceId);
            Assert.Equal(Operation.WorkspaceGeneration, request.Context.WorkspaceGeneration);
            Assert.Equal(Operation.WorkingDirectoryIdentity, request.Context.WorkingDirectoryIdentity);
            Assert.Matches("^test/project/[0-9a-f]{64}$", request.Context.ActionKey);
            Assert.Equal(DurableReplayClass.Never, request.ReplayClass);
            Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
            Assert.Equal("dotnet", request.Command.FileName);
            Assert.Equal(3, request.Command.Arguments.Count);
            Assert.Equal("--nologo", request.Command.Arguments[2]);
        });
    }

    private static int?[] Counts(CommandResult result) => [result.TotalTests, result.PassedTests, result.FailedTests, result.SkippedTests];
    private static Task<CommandResult> Run(DotnetTool sut, string root, bool durable) => durable
        ? sut.TestAsync(root, Operation, CancellationToken.None) : sut.TestAsync(root, CancellationToken.None);
    private static DotnetTool CreateTool(RecordingExecution execution, bool durable) => durable
        ? new DotnetTool(execution, execution, new FixedFingerprint()) : new DotnetTool(execution);

    private static CommandResult Result(int index, string? field = null, int value = 0, long ticks = 10)
    {
        var counts = new Dictionary<string, int> { ["total"] = 1, ["passed"] = 1, ["failed"] = 0, ["skipped"] = 0 };
        if (field is not null) counts[field] = value;
        // Total overflow remains coherent passing evidence. Isolated other-counter
        // overflows use an already failed result: success admission must not bless
        // contradictory counts merely to reach this independent arithmetic boundary.
        if (field == "total") counts["passed"] = value;
        var alreadyFailed = field is "passed" or "failed" or "skipped";
        return new CommandResult
        {
            Status = alreadyFailed ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded,
            FileName = "dotnet", Arguments = "test", ExitCode = alreadyFailed ? null : 0,
            StandardOutput = $"project-{index}\nFailed:{counts["failed"]} Passed:{counts["passed"]} Skipped:{counts["skipped"]} Total:{counts["total"]}",
            StandardError = $"stderr-{index}", Duration = TimeSpan.FromTicks(ticks)
        };
    }

    private sealed class RecordingExecution(Func<int, CommandResult> resultFactory) : IShellTool, IDurableCommandExecutor
    {
        private readonly Dictionary<string, CommandResult> _receipts = new(StringComparer.Ordinal);
        public List<ShellCommand> Dispatched { get; } = [];
        public List<DurableCommandRequest> Requests { get; } = [];
        public int ReusedReceipts { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            var index = Dispatched.Count;
            Dispatched.Add(command);
            return Task.FromResult(resultFactory(index));
        }
        public async Task<CommandResult> ExecuteAsync(DurableCommandRequest request, IDurableCommandDispatcher dispatcher, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_receipts.TryGetValue(request.Context.ActionKey, out var receipt))
            {
                ReusedReceipts++;
                return Clone(receipt);
            }
            var result = await dispatcher.DispatchAsync("owned-aggregate-" + _receipts.Count, cancellationToken);
            _receipts.Add(request.Context.ActionKey, Clone(result));
            return result;
        }
        private static CommandResult Clone(CommandResult result) => new()
        {
            Status = result.Status, FileName = result.FileName, Arguments = result.Arguments, ExitCode = result.ExitCode,
            StandardOutput = result.StandardOutput, StandardError = result.StandardError, Duration = result.Duration
        };
    }

    private sealed class FixedFingerprint : IWorkspaceFingerprintProvider
    {
        public Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken) => Task.FromResult(new string('a', 64));
    }

    private sealed class OwnedProjects : IDisposable
    {
        private readonly string _temp = Path.GetFullPath(Path.GetTempPath());
        public string Root { get; }
        public OwnedProjects(int count = 3)
        {
            Root = Path.Combine(_temp, "codingagent-aggregate-overflow-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            for (var i = 0; i < count; i++)
                File.WriteAllText(Path.Combine(Root, $"Project{i}.csproj"), "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        }
        public void Dispose()
        {
            var full = Path.GetFullPath(Root);
            Assert.StartsWith(Path.TrimEndingDirectorySeparator(_temp) + Path.DirectorySeparatorChar, full, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("codingagent-aggregate-overflow-", Path.GetFileName(full), StringComparison.Ordinal);
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
    }
}
