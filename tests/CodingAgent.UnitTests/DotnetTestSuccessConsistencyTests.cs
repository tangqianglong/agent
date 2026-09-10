using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DotnetTestSuccessConsistencyTests
{
    private static readonly string[] Routes = ["fallback", "configured", "discovered"];
    private static readonly DurableOperationContext Operation = new(
        "validation/consistency", "test", "consistency-workspace",
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Guid.Parse("22222222-2222-2222-2222-222222222222"));

    public static IEnumerable<object[]> Contradictions()
    {
        foreach (var route in Routes)
            foreach (var durable in new[] { false, true })
                foreach (var kind in new[] { "failed", "excess", "deficit", "wide-sum", "nonzero-exit", "missing-exit" })
                    yield return [route, durable, kind];
    }

    [Theory, MemberData(nameof(Contradictions))]
    public async Task PublicTestPaths_RejectContradictorySuccess_WithoutRetry(string route, bool durable, string kind)
    {
        using var fixture = new OwnedFixture(route);
        var observed = ContradictoryResult(kind);
        var execution = new RecordingExecution(_ => Clone(observed));
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await Run(CreateTool(execution, durable), fixture.Root, durable));
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.False(result.IsSuccess);
        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.False(Validation(result).IsSuccessful);
        Assert.Equal(observed.ExitCode, result.ExitCode);
        Assert.Equal(observed.Duration, result.Duration);
        Assert.Equal(observed.StandardOutput, result.StandardOutput);
        Assert.Contains("dotnet test rejected:", result.StandardError, StringComparison.Ordinal);
        Assert.Single(execution.Dispatched);
        if (durable) AssertRequests(execution.Requests, route);
    }

    public static IEnumerable<object[]> AcceptedResults()
    {
        foreach (var route in Routes)
            foreach (var durable in new[] { false, true })
                foreach (var kind in new[] { "ordinary", "all-skipped", "int-boundary" })
                    yield return [route, durable, kind];
    }

    [Theory, MemberData(nameof(AcceptedResults))]
    public async Task ConsistentSuccess_RetainsExistingDiscoveryPolicy_AndExactLimits(string route, bool durable, string kind)
    {
        using var fixture = new OwnedFixture(route);
        var observed = kind switch
        {
            "all-skipped" => Reported(3, 0, 0, 3),
            "int-boundary" => Reported(int.MaxValue, int.MaxValue, 0, 0),
            _ => Reported(4, 3, 0, 1)
        };
        var execution = new RecordingExecution(_ => Clone(observed));
        var result = await Run(CreateTool(execution, durable), fixture.Root, durable);
        Assert.True(result.IsSuccess);
        Assert.True(Validation(result).IsSuccessful);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(observed.Duration, result.Duration);
        Assert.Equal(observed.StandardOutput, result.StandardOutput);
        Assert.Equal(observed.StandardError, result.StandardError);
        Assert.Equal(kind switch
        {
            "all-skipped" => new int?[] { 3, 0, 0, 3 },
            "int-boundary" => [int.MaxValue, int.MaxValue, 0, 0],
            _ => [4, 3, 0, 1]
        }, Counts(result));
        Assert.Single(execution.Dispatched);
        if (durable) AssertRequests(execution.Requests, route);
    }

    public static IEnumerable<object[]> ExistingFailures()
    {
        foreach (var route in Routes)
            foreach (var status in new[] { CommandExecutionStatus.Failed, CommandExecutionStatus.TimedOut, CommandExecutionStatus.Cancelled })
                foreach (int? exit in new int?[] { null, 17 })
                    yield return [route, status, exit!];
    }

    [Theory, MemberData(nameof(ExistingFailures))]
    public async Task ExistingNonSuccess_KeepsClassification_AndDoesNotInventMissingExit(string route, CommandExecutionStatus status, int? exit)
    {
        using var fixture = new OwnedFixture(route);
        var execution = new RecordingExecution(_ =>
        {
            var result = Reported(1, 3, 2, 0);
            result.Status = status;
            result.ExitCode = exit;
            return result;
        });
        var actual = await Run(CreateTool(execution, false), fixture.Root, false);
        Assert.Equal(status, actual.Status);
        Assert.False(actual.IsSuccess);
        Assert.Equal(exit, actual.ExitCode);
        Assert.Equal("owned stderr", actual.StandardError);
        Assert.Equal(new int?[] { 1, 3, 2, 0 }, Counts(actual));
        Assert.Single(execution.Dispatched);
    }

    [Fact]
    public async Task EveryProjectIsAdmitted_CompensatingBadSumsCannotRestoreSuccess()
    {
        using var fixture = new OwnedFixture("discovered", 3);
        var execution = new RecordingExecution(i => i switch
        {
            0 => Reported(3, 2, 0, 0),
            1 => Reported(1, 2, 0, 0),
            _ => Reported(1, 1, 0, 0)
        });
        var result = await Run(CreateTool(execution, false), fixture.Root, false);
        Assert.False(result.IsSuccess);
        Assert.False(Validation(result).IsSuccessful);
        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Equal(new int?[] { 5, 5, 0, 0 }, Counts(result));
        Assert.Contains("inconsistent test counters", result.StandardError, StringComparison.Ordinal);
        // Ordinary failure still collects the other projects; this is not a retry.
        Assert.Equal(3, execution.Dispatched.Count);
        Assert.Equal(3, execution.Dispatched.Select(x => x.Arguments[1]).Distinct().Count());
    }

    public static IEnumerable<object[]> OutputLimits()
    {
        foreach (var route in Routes)
            foreach (var limit in new[] { 1, 80, 512 }) yield return [route, limit];
    }

    [Theory, MemberData(nameof(OutputLimits))]
    public async Task SyntheticRejection_UsesConstructionTimeDiagnosticLimit(string route, int limit)
    {
        using var fixture = new OwnedFixture(route);
        var execution = new RecordingExecution(_ =>
        {
            var result = ContradictoryResult("failed");
            result.StandardError = new string('e', 2_000);
            return result;
        });
        var options = new AgentOptions { MaxCommandOutputLength = limit };
        var tool = CreateTool(execution, false, options);
        options.MaxCommandOutputLength = 100_000;
        var result = await Run(tool, fixture.Root, false);
        Assert.False(result.IsSuccess);
        Assert.True(result.StandardError.Length <= limit);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new int?[] { 4, 2, 1, 1 }, Counts(result));
        Assert.Single(execution.Dispatched);
    }

    [Fact]
    public async Task PreCancellation_StillPreventsAllDispatch()
    {
        using var fixture = new OwnedFixture("discovered");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var execution = new RecordingExecution(_ => Reported(1, 1, 0, 0));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateTool(execution, false).TestAsync(fixture.Root, cancellation.Token));
        Assert.Empty(execution.Dispatched);
    }

    [Fact]
    public async Task DispatchExceptions_AreNotSwallowedAsInconsistentResults()
    {
        using var fixture = new OwnedFixture("fallback");
        var expected = new IOException("owned failure");
        var execution = new RecordingExecution(_ => throw expected);
        var actual = await Assert.ThrowsAsync<IOException>(() => Run(CreateTool(execution, false), fixture.Root, false));
        Assert.Same(expected, actual);
        Assert.Single(execution.Dispatched);
    }

    [Fact]
    public async Task SimulatedReceiptReuse_IsReadmitted_WithoutAnotherPhysicalDispatch()
    {
        using var fixture = new OwnedFixture("discovered");
        var execution = new RecordingExecution(_ => ContradictoryResult("failed"));
        var tool = CreateTool(execution, true);
        var first = await Run(tool, fixture.Root, true);
        var second = await Run(tool, fixture.Root, true);
        Assert.False(first.IsSuccess);
        Assert.False(second.IsSuccess);
        Assert.Equal(first.Status, second.Status);
        Assert.Equal(Counts(first), Counts(second));
        Assert.Equal(first.StandardError, second.StandardError);
        Assert.Single(execution.Dispatched);
        Assert.Equal(1, execution.ReusedReceipts);
        Assert.Equal(2, execution.Requests.Count);
        AssertRequests(execution.Requests, "discovered");
        Assert.Equal(execution.Requests[0].Context, execution.Requests[1].Context);
        Assert.Equal(execution.Requests[0].WorkspaceFingerprint, execution.Requests[1].WorkspaceFingerprint);
        Assert.Equal(execution.Requests[0].Command.Arguments, execution.Requests[1].Command.Arguments);
    }

    private static CommandResult ContradictoryResult(string kind) => kind switch
    {
        "failed" => Reported(4, 2, 1, 1),
        "excess" => Reported(4, 3, 0, 2),
        "deficit" => Reported(4, 1, 0, 1),
        "wide-sum" => Reported(int.MaxValue, int.MaxValue, 0, int.MaxValue),
        "nonzero-exit" => Reported(4, 3, 0, 1, 7),
        "missing-exit" => Reported(4, 3, 0, 1, null),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    private static CommandResult Reported(int total, int passed, int failed, int skipped, int? exit = 0) => new()
    {
        Status = CommandExecutionStatus.Succeeded, FileName = "dotnet", Arguments = "test", ExitCode = exit,
        StandardOutput = $"Failed:{failed} Passed:{passed} Skipped:{skipped} Total:{total}",
        StandardError = "owned stderr", Duration = TimeSpan.FromSeconds(2)
    };
    private static CommandResult Clone(CommandResult result) => new()
    {
        Status = result.Status, FileName = result.FileName, Arguments = result.Arguments, ExitCode = result.ExitCode,
        StandardOutput = result.StandardOutput, StandardError = result.StandardError, Duration = result.Duration
    };
    private static int?[] Counts(CommandResult result) => [result.TotalTests, result.PassedTests, result.FailedTests, result.SkippedTests];
    private static ValidationSummary Validation(CommandResult test) => new()
    {
        Restore = new CommandResult { Status = CommandExecutionStatus.Succeeded },
        Build = new CommandResult { Status = CommandExecutionStatus.Succeeded }, Test = test
    };
    private static Task<CommandResult> Run(DotnetTool tool, string root, bool durable) => durable
        ? tool.TestAsync(root, Operation, CancellationToken.None) : tool.TestAsync(root, CancellationToken.None);
    private static DotnetTool CreateTool(RecordingExecution execution, bool durable, AgentOptions? options = null) => durable
        ? new DotnetTool(execution, execution, new FixedFingerprint(), options ?? new AgentOptions())
        : new DotnetTool(execution, options ?? new AgentOptions());
    private static void AssertRequests(IEnumerable<DurableCommandRequest> requests, string route)
    {
        Assert.NotEmpty(requests);
        Assert.All(requests, request =>
        {
            Assert.Equal(Operation.NodeKey, request.Context.NodeKey);
            Assert.Equal(Operation.WorkspaceId, request.Context.WorkspaceId);
            Assert.Equal(Operation.WorkspaceGeneration, request.Context.WorkspaceGeneration);
            Assert.Equal(Operation.WorkingDirectoryIdentity, request.Context.WorkingDirectoryIdentity);
            if (route == "discovered") Assert.Matches("^test/project/[0-9a-f]{64}$", request.Context.ActionKey);
            else Assert.Equal(Operation.ActionKey, request.Context.ActionKey);
            Assert.Equal(DurableReplayClass.Never, request.ReplayClass);
            Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
            Assert.Equal("dotnet", request.Command.FileName);
            Assert.Equal("test", request.Command.Arguments[0]);
            Assert.Equal("--nologo", request.Command.Arguments[^1]);
            Assert.Equal(route == "discovered" ? 3 : 2, request.Command.Arguments.Count);
        });
    }

    private sealed class RecordingExecution(Func<int, CommandResult> resultFactory) : IShellTool, IDurableCommandExecutor
    {
        private readonly Dictionary<string, CommandResult> _receipts = new(StringComparer.Ordinal);
        public List<ShellCommand> Dispatched { get; } = [];
        public List<DurableCommandRequest> Requests { get; } = [];
        public int ReusedReceipts { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Dispatched.Add(command);
            return Task.FromResult(resultFactory(Dispatched.Count - 1));
        }
        public async Task<CommandResult> ExecuteAsync(DurableCommandRequest request, IDurableCommandDispatcher dispatcher, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_receipts.TryGetValue(request.Context.ActionKey, out var receipt))
            {
                ReusedReceipts++;
                return Clone(receipt);
            }
            // Only a simulated receipt cache, not a journal/process/provider acceptance fixture.
            var result = await dispatcher.DispatchAsync("owned-consistency-" + _receipts.Count, cancellationToken);
            _receipts.Add(request.Context.ActionKey, Clone(result));
            return result;
        }
    }
    private sealed class FixedFingerprint : IWorkspaceFingerprintProvider
    {
        public Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken) => Task.FromResult(new string('b', 64));
    }
    private sealed class OwnedFixture : IDisposable
    {
        private readonly string _temp = Path.GetFullPath(Path.GetTempPath());
        private readonly List<string> _files = [];
        public string Root { get; }
        public OwnedFixture(string route, int count = 1)
        {
            Root = Path.Combine(_temp, "codingagent-success-consistency-" + Guid.NewGuid().ToString("N"));
            Assert.False(Directory.Exists(Root));
            Directory.CreateDirectory(Root);
            if (route == "configured") Write("codingagent.json", "{\"test\":[\"test\",\"--nologo\"]}");
            if (route == "discovered")
                for (var i = 0; i < count; i++) Write($"Check{i}.csproj", "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        }
        private void Write(string name, string content)
        {
            var path = Path.Combine(Root, name);
            File.WriteAllText(path, content);
            _files.Add(path);
        }
        public void Dispose()
        {
            var full = Path.GetFullPath(Root);
            Assert.StartsWith(Path.TrimEndingDirectorySeparator(_temp) + Path.DirectorySeparatorChar, full, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("codingagent-success-consistency-", Path.GetFileName(full), StringComparison.Ordinal);
            foreach (var file in _files)
            {
                Assert.Equal(full, Path.GetDirectoryName(Path.GetFullPath(file)));
                File.Delete(file);
            }
            // Never recursively remove unexpected or user-created files.
            Directory.Delete(full, recursive: false);
        }
    }
}
