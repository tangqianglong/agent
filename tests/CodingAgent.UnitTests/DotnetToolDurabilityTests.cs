using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DotnetToolDurabilityTests : IDisposable
{
    private static readonly Guid WorkspaceId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid WorkspaceGeneration = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-dotnet-durability-tests",
        Guid.NewGuid().ToString("N"));

    public DotnetToolDurabilityTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task TestAsync_MultipleProjects_UseDistinctStableActionKeys()
    {
        CreateTestProject("Checks/Alpha.csproj");
        CreateTestProject("Verification/Beta.csproj");
        var durableExecutor = new RecordingDurableCommandExecutor();
        var fingerprintProvider = new FixedWorkspaceFingerprintProvider();
        var shell = new RejectingShellTool();
        var sut = new DotnetTool(shell, durableExecutor, fingerprintProvider);
        var operation = new DurableOperationContext(
            "validation/isolated/pass/0",
            "test",
            "isolated-workspace",
            WorkspaceId,
            WorkspaceGeneration);

        var first = await sut.TestAsync(_root, operation, CancellationToken.None);
        var firstRequests = durableExecutor.Requests.ToArray();
        durableExecutor.Requests.Clear();
        var second = await sut.TestAsync(_root, operation, CancellationToken.None);
        var secondRequests = durableExecutor.Requests.ToArray();

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal(2, firstRequests.Length);
        Assert.Equal(2, secondRequests.Length);
        Assert.Equal(0, shell.ExecutionCount);
        Assert.All(firstRequests, request =>
        {
            Assert.Equal(operation.NodeKey, request.Context.NodeKey);
            Assert.Equal(operation.WorkingDirectoryIdentity, request.Context.WorkingDirectoryIdentity);
            Assert.Equal(WorkspaceId, request.Context.WorkspaceId);
            Assert.Equal(WorkspaceGeneration, request.Context.WorkspaceGeneration);
            Assert.Matches("^test/project/[0-9a-f]{64}$", request.Context.ActionKey);
            Assert.Equal(DurableReplayClass.Never, request.ReplayClass);
            Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
            Assert.DoesNotContain("--no-build", request.Command.Arguments);
        });

        var firstByProject = RequestsByProject(firstRequests);
        var secondByProject = RequestsByProject(secondRequests);
        Assert.Equal(firstByProject.Keys.OrderBy(key => key), secondByProject.Keys.OrderBy(key => key));
        Assert.Equal(2, firstByProject.Values.Distinct(StringComparer.Ordinal).Count());
        foreach (var project in firstByProject.Keys)
            Assert.Equal(firstByProject[project], secondByProject[project]);
    }

    private static Dictionary<string, string> RequestsByProject(IEnumerable<DurableCommandRequest> requests) =>
        requests.ToDictionary(
            request => request.Command.Arguments[1],
            request => request.Context.ActionKey,
            StringComparer.OrdinalIgnoreCase);

    private void CreateTestProject(string relativePath)
    {
        var path = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(
            path,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class RecordingDurableCommandExecutor : IDurableCommandExecutor
    {
        public List<DurableCommandRequest> Requests { get; } = [];

        public Task<CommandResult> ExecuteAsync(
            DurableCommandRequest request,
            IDurableCommandDispatcher dispatcher,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = "dotnet",
                Arguments = string.Join(' ', request.Command.Arguments),
                ExitCode = 0,
                StandardOutput = "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1"
            });
        }
    }

    private sealed class FixedWorkspaceFingerprintProvider : IWorkspaceFingerprintProvider
    {
        public Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken) =>
            Task.FromResult(new string('a', 64));
    }

    private sealed class RejectingShellTool : IShellTool
    {
        public int ExecutionCount { get; private set; }

        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            throw new InvalidOperationException("The durable executor should own physical dispatch in this test.");
        }
    }
}
