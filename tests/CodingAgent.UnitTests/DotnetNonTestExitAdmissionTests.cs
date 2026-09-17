using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DotnetNonTestExitAdmissionTests
{
    private static readonly string[] Routes = ["restore-default", "restore-configured", "build-default", "build-configured", "format", "lint"];
    private static readonly DurableOperationContext Operation = new("validation/non-test-exit", "quality", "owned-workspace",
        Guid.Parse("29c4d190-1cbf-41f4-93d7-9e63fb3048d9"), Guid.Parse("13b56b4c-952c-431d-936d-ac790b0dcb85"));
    private const string Diagnostic = "successful process requires a zero exit code";

    public static IEnumerable<object?[]> Contradictions()
    {
        foreach (var route in Routes)
        foreach (var durable in new[] { false, true })
        foreach (int? exit in new int?[] { null, 13, -1 })
            yield return [route, durable, exit];
    }

    public static IEnumerable<object[]> Healthy()
    {
        foreach (var route in Routes)
        foreach (var durable in new[] { false, true })
            yield return [route, durable];
    }

    public static IEnumerable<object[]> ExistingFailures()
    {
        foreach (var row in Healthy())
        foreach (var status in new[] { CommandExecutionStatus.Failed, CommandExecutionStatus.TimedOut,
                     CommandExecutionStatus.Cancelled, CommandExecutionStatus.Rejected, CommandExecutionStatus.Skipped })
            yield return [row[0], row[1], status];
    }

    public static IEnumerable<object[]> OutputBudgets()
    {
        foreach (var row in Healthy())
        foreach (var limit in new[] { 1, 128 })
            yield return [row[0], row[1], limit];
    }

    public static IEnumerable<object[]> Exceptions()
    {
        foreach (var row in Healthy())
        foreach (var cancellation in new[] { false, true })
            yield return [row[0], row[1], cancellation];
    }

    [Theory]
    [MemberData(nameof(Contradictions))]
    public async Task ContradictorySuccessfulExitIsRejectedBeforeValidationOrLaterGate(string route, bool durable, int? exit)
    {
        using var fixture = new OwnedConfiguration(route);
        var raw = Reported(CommandExecutionStatus.Succeeded, exit);
        var before = Fields(raw);
        var execution = new RecordingExecution(index => index == TargetIndex(route) ? raw : Reported());
        var observed = await Run(execution, fixture.Root, route, durable);

        Assert.False(observed.Result.IsSuccess);
        Assert.Equal(CommandExecutionStatus.Failed, observed.Result.Status);
        Assert.Equal(exit, observed.Result.ExitCode);
        Assert.NotSame(raw, observed.Result);
        Assert.Equal(before, Fields(raw)); // Admission must not rewrite a cached/backend-owned receipt.
        AssertRetainedFields(raw, observed.Result);
        Assert.StartsWith(raw.StandardError, observed.Result.StandardError, StringComparison.Ordinal);
        Assert.Contains(Diagnostic, observed.Result.StandardError, StringComparison.Ordinal);
        Assert.False(Validation(route, observed).IsSuccessful);
        AssertDispatch(execution, fixture.Root, route, durable, success: false);
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public async Task ConfirmedZeroExitRemainsSuccessfulWithOriginalEvidenceAndOrder(string route, bool durable)
    {
        using var fixture = new OwnedConfiguration(route);
        var raw = Reported();
        var before = Fields(raw);
        var execution = new RecordingExecution(index => index == TargetIndex(route) ? raw : Reported());
        var observed = await Run(execution, fixture.Root, route, durable);
        Assert.True(observed.Result.IsSuccess);
        Assert.Equal(before, Fields(observed.Result));
        Assert.Equal(before, Fields(raw));
        Assert.True(Validation(route, observed).IsSuccessful);
        AssertDispatch(execution, fixture.Root, route, durable, success: true);
    }

    [Theory]
    [MemberData(nameof(ExistingFailures))]
    public async Task ExistingNonSuccessKeepsStatusNullableExitAndDiagnostics(string route, bool durable, CommandExecutionStatus status)
    {
        using var fixture = new OwnedConfiguration(route);
        // A real failure may have zero, nonzero or no exit. Never "repair" it into success.
        int? exit = status switch { CommandExecutionStatus.Failed => 0, CommandExecutionStatus.Rejected => 19, _ => null };
        var raw = Reported(status, exit);
        var before = Fields(raw);
        var execution = new RecordingExecution(index => index == TargetIndex(route) ? raw : Reported());
        var observed = await Run(execution, fixture.Root, route, durable);
        Assert.False(observed.Result.IsSuccess);
        Assert.Equal(before, Fields(observed.Result));
        Assert.Equal(before, Fields(raw));
        Assert.False(Validation(route, observed).IsSuccessful);
        AssertDispatch(execution, fixture.Root, route, durable, success: false);
    }

    [Theory]
    [MemberData(nameof(OutputBudgets))]
    public async Task RejectionDiagnosticRespectsCapturedBudgetEvenIfOptionsLaterGrow(string route, bool durable, int limit)
    {
        using var fixture = new OwnedConfiguration(route);
        var raw = Reported(CommandExecutionStatus.Succeeded, null);
        raw.StandardError = new string('e', 2048);
        var before = Fields(raw);
        var execution = new RecordingExecution(index => index == TargetIndex(route) ? raw : Reported());
        var options = new AgentOptions { MaxCommandOutputLength = limit };
        var tool = CreateTool(execution, durable, options);
        options.MaxCommandOutputLength = 4096;
        var observed = await Run(execution, fixture.Root, route, durable, tool);
        Assert.False(observed.Result.IsSuccess);
        Assert.Equal(CommandExecutionStatus.Failed, observed.Result.Status);
        Assert.Null(observed.Result.ExitCode);
        Assert.InRange(observed.Result.StandardError.Length, 1, limit);
        Assert.Equal(before, Fields(raw));
        AssertRetainedFields(raw, observed.Result);
        AssertDispatch(execution, fixture.Root, route, durable, success: false);
    }

    [Theory]
    [MemberData(nameof(Healthy))]
    public async Task RepeatedAdmissionDoesNotAccumulateDiagnosticsOrPromoteAnUnconfirmedExit(string route, bool durable)
    {
        using var fixture = new OwnedConfiguration(route);
        var raw = Reported(CommandExecutionStatus.Succeeded, 13);
        var before = Fields(raw);
        var perRun = route == "lint" ? 2 : 1;
        var execution = new RecordingExecution(index => index % perRun == TargetIndex(route) ? raw : Reported());
        var tool = CreateTool(execution, durable);
        var first = await Run(execution, fixture.Root, route, durable, tool);
        var second = await Run(execution, fixture.Root, route, durable, tool);
        Assert.False(first.Result.IsSuccess);
        Assert.False(second.Result.IsSuccess);
        Assert.NotSame(first.Result, second.Result);
        Assert.Equal(Fields(first.Result), Fields(second.Result));
        Assert.Equal(before, Fields(raw));
        Assert.Equal(perRun * 2, execution.Commands.Count);
        Assert.Equal(durable ? perRun * 2 : 0, execution.Requests.Count);
        Assert.Equal(durable ? 0 : perRun * 2, execution.ShellCalls);
        if (durable)
        {
            for (var i = 0; i < perRun; i++)
            {
                var firstRequest = execution.Requests[i];
                var secondRequest = execution.Requests[i + perRun];
                Assert.Equal(firstRequest.Context, secondRequest.Context);
                Assert.Equal(firstRequest.Command.Arguments, secondRequest.Command.Arguments);
                Assert.Equal(firstRequest.WorkspaceFingerprint, secondRequest.WorkspaceFingerprint);
                Assert.Equal(firstRequest.ReplayClass, secondRequest.ReplayClass);
                Assert.Equal("dotnet-tool-command/v3", secondRequest.HandlerVersion);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Exceptions))]
    public async Task DispatchExceptionsAndCancellationStillPropagateUnchanged(string route, bool durable, bool cancellation)
    {
        using var fixture = new OwnedConfiguration(route);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Exception expected = cancellation ? new OperationCanceledException(canceled.Token)
            : new InvalidOperationException("synthetic non-test dispatch failure");
        var execution = new RecordingExecution(index => index == TargetIndex(route) ? throw expected : Reported());
        var actual = await Record.ExceptionAsync(() => Run(execution, fixture.Root, route, durable));
        Assert.Same(expected, actual);
        AssertDispatch(execution, fixture.Root, route, durable, success: false);
    }

    private static int TargetIndex(string route) => route == "lint" ? 1 : 0;
    private static CommandResult Reported(CommandExecutionStatus status = CommandExecutionStatus.Succeeded, int? exit = 0) => new()
    {
        Status = status, ExitCode = exit, FileName = "backend-dotnet", Arguments = "observed-arguments",
        StandardOutput = "observed stdout", StandardError = "observed stderr", Duration = TimeSpan.FromTicks(73),
        TotalTests = 7, PassedTests = 4, FailedTests = 2, SkippedTests = 1
    };
    private static object?[] Fields(CommandResult r) => [r.Status, r.ExitCode, r.FileName, r.Arguments,
        r.StandardOutput, r.StandardError, r.Duration, r.TotalTests, r.PassedTests, r.FailedTests, r.SkippedTests];
    private static void AssertRetainedFields(CommandResult raw, CommandResult result)
    {
        Assert.Equal(raw.FileName, result.FileName);
        Assert.Equal(raw.Arguments, result.Arguments);
        Assert.Equal(raw.StandardOutput, result.StandardOutput);
        Assert.Equal(raw.Duration, result.Duration);
        Assert.Equal(new int?[] { raw.TotalTests, raw.PassedTests, raw.FailedTests, raw.SkippedTests },
            new int?[] { result.TotalTests, result.PassedTests, result.FailedTests, result.SkippedTests });
    }
    private static DotnetTool CreateTool(RecordingExecution execution, bool durable, AgentOptions? options = null) => durable
        ? new DotnetTool(execution, execution, execution, options ?? new AgentOptions())
        : new DotnetTool(execution, options ?? new AgentOptions());
    private sealed record Observation(CommandResult Result, IReadOnlyDictionary<string, CommandResult> Gates);
    private static async Task<Observation> Run(RecordingExecution execution, string root, string route, bool durable, DotnetTool? tool = null)
    {
        tool ??= CreateTool(execution, durable);
        if (route.StartsWith("restore", StringComparison.Ordinal))
            return new(durable ? await tool.RestoreAsync(root, Operation, CancellationToken.None)
                : await tool.RestoreAsync(root, CancellationToken.None), new Dictionary<string, CommandResult>());
        if (route.StartsWith("build", StringComparison.Ordinal))
            return new(durable ? await tool.BuildAsync(root, Operation, CancellationToken.None)
                : await tool.BuildAsync(root, CancellationToken.None), new Dictionary<string, CommandResult>());
        var gates = durable ? await tool.RunConfiguredQualityGatesAsync(root, Operation, CancellationToken.None)
            : await tool.RunConfiguredQualityGatesAsync(root, CancellationToken.None);
        return new(gates[route], gates);
    }
    private static ValidationSummary Validation(string route, Observation observation) => new()
    {
        Restore = route.StartsWith("restore", StringComparison.Ordinal) ? observation.Result : Reported(),
        Build = route.StartsWith("build", StringComparison.Ordinal) ? observation.Result : Reported(),
        Test = Reported(), QualityGates = observation.Gates.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase)
    };
    private static void AssertDispatch(RecordingExecution execution, string root, string route, bool durable, bool success)
    {
        var named = route is "format" or "lint";
        var count = named && (success || route == "lint") ? 2 : 1;
        Assert.Equal(count, execution.Commands.Count);
        Assert.Equal(durable ? count : 0, execution.Requests.Count);
        Assert.Equal(durable ? count : 0, execution.FingerprintCalls);
        Assert.Equal(durable ? 0 : count, execution.ShellCalls);
        for (var i = 0; i < count; i++)
        {
            string[] expected = named ? i == 0 ? ["format", "--verify-no-changes"]
                : ["format", "whitespace", "--verify-no-changes"]
                : [route.Split('-')[0], route.EndsWith("configured", StringComparison.Ordinal) ? "--verbosity" : "--nologo"];
            if (!named && route.EndsWith("configured", StringComparison.Ordinal)) expected = [.. expected, "quiet"];
            Assert.Equal("dotnet", execution.Commands[i].FileName);
            Assert.Equal(root, execution.Commands[i].WorkingDirectory);
            Assert.Equal(expected, execution.Commands[i].Arguments);
            if (!durable) continue;
            var request = execution.Requests[i];
            Assert.Equal(Operation.NodeKey, request.Context.NodeKey);
            Assert.Equal(Operation.WorkingDirectoryIdentity, request.Context.WorkingDirectoryIdentity);
            Assert.Equal(Operation.WorkspaceId, request.Context.WorkspaceId);
            Assert.Equal(Operation.WorkspaceGeneration, request.Context.WorkspaceGeneration);
            Assert.Equal(named ? "quality/" + (i == 0 ? "format" : "lint") : "quality", request.Context.ActionKey);
            Assert.Equal(named ? DurableReplayClass.Never : DurableReplayClass.VerifyThenRetry, request.ReplayClass);
            Assert.Equal(new string('a', 64), request.WorkspaceFingerprint);
            Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
        }
    }

    private sealed class RecordingExecution(Func<int, CommandResult> next) : IShellTool, IDurableCommandExecutor, IWorkspaceFingerprintProvider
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
        public Task<CommandResult> ExecuteAsync(DurableCommandRequest request, IDurableCommandDispatcher dispatcher, CancellationToken token)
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

    private sealed class OwnedConfiguration : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-dotnet-durability-tests"));
        public string Root { get; }
        public OwnedConfiguration(string route)
        {
            Root = Path.Combine(_parent, "exit-admission-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            string? json = route switch
            {
                "restore-configured" => "{\"restore\":[\"restore\",\"--verbosity\",\"quiet\"]}",
                "build-configured" => "{\"build\":[\"build\",\"--verbosity\",\"quiet\"]}",
                "format" or "lint" => "{\"requiredGates\":[\"format\",\"lint\"],\"format\":[\"format\",\"--verify-no-changes\"],\"lint\":[\"format\",\"whitespace\",\"--verify-no-changes\"]}",
                _ => null
            };
            if (json is not null) File.WriteAllText(Path.Combine(Root, "codingagent.json"), json);
        }
        public void Dispose()
        {
            var resolved = Path.GetFullPath(Root);
            if (!resolved.StartsWith(_parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(resolved), _parent, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the owned fixture directory.");
            // Delete only the known generated input and empty owned leaf; never recurse.
            File.Delete(Path.Combine(resolved, "codingagent.json"));
            Directory.Delete(resolved, recursive: false);
        }
    }
}
