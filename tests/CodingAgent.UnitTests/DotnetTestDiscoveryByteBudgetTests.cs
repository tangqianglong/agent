using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DotnetTestDiscoveryByteBudgetTests
{
    private const string Rejection = "Test project discovery could not safely inspect every project file.";
    private const string TestXml = "<Project><!--私有-project-sentinel--><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>";
    private const string NonTestXml = "<Project><!--私有-project-sentinel--><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>";
    private static readonly string[] Profiles = ["tests", "mixed", "no-tests", "utf16", "utf32"];
    private static readonly DurableOperationContext Operation = new("validation/discovery", "test", "owned-workspace",
        Guid.Parse("ae8bdfab-e40f-4c2f-80ee-4fb1b680ac48"), Guid.Parse("fe7e3b3c-b0a1-4fb5-b18a-6c3111264d28"));

    public static IEnumerable<object[]> ProfileModes()
    {
        foreach (var profile in Profiles)
        foreach (var durable in new[] { false, true }) yield return [profile, durable];
    }
    public static IEnumerable<object[]> Rejections()
    {
        foreach (var row in ProfileModes())
        foreach (var boundary in new[] { "one-byte-short", "exhausted" }) yield return [row[0], row[1], boundary];
    }
    public static IEnumerable<object[]> Accepted()
    {
        foreach (var row in ProfileModes())
        foreach (var boundary in new[] { "exact", "spare", "long-max" }) yield return [row[0], row[1], boundary];
    }

    [Theory, MemberData(nameof(Rejections))]
    public async Task AggregateProjectBytes_RejectBeforeAnyDispatch(string profile, bool durable, string boundary)
    {
        using var files = new OwnedFiles();
        var input = files.WriteProjects(profile);
        var budget = boundary == "one-byte-short" ? input.TotalBytes - 1 : input.LargestFile;
        Assert.True(input.LargestFile <= budget);
        var execution = new RecordingExecution();
        var tool = Create(execution, durable, Options(input.LargestFile, budget));
        var error = await Assert.ThrowsAsync<IOException>(() => Run(tool, files.Root, durable));
        AssertSanitized(error);
        AssertNoDispatch(execution);
    }

    [Theory, MemberData(nameof(Accepted))]
    public async Task AdmittedProjectBytes_PreserveCommandsAndDurableContract(string profile, bool durable, string boundary)
    {
        using var files = new OwnedFiles();
        var input = files.WriteProjects(profile);
        var budget = boundary == "long-max" ? long.MaxValue : input.TotalBytes + (boundary == "spare" ? 1 : 0);
        var execution = new RecordingExecution();
        var tool = Create(execution, durable, Options(input.LargestFile, budget));
        var result = await Run(tool, files.Root, durable);
        AssertHealthy(execution, result, files.Root, input.TestProjects, durable);
    }

    [Theory]
    [InlineData(false, 0L)]
    [InlineData(true, 0L)]
    [InlineData(false, -1L)]
    [InlineData(true, -1L)]
    [InlineData(false, long.MinValue)]
    [InlineData(true, long.MinValue)]
    public void NonpositiveAggregateBudget_RejectsAtConstruction(bool durable, long budget)
    {
        var execution = new RecordingExecution();
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => Create(execution, durable, Options(1024, budget)));
        Assert.Equal("MaxWorkspaceBytes", error.ParamName);
        AssertNoDispatch(execution);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ConstructionSnapshot_CannotBeWidenedOrNarrowed(bool durable, bool initiallyAdmitted)
    {
        using var files = new OwnedFiles();
        var input = files.WriteProjects("tests");
        var options = Options(input.LargestFile, initiallyAdmitted ? input.TotalBytes : input.TotalBytes - 1);
        var execution = new RecordingExecution();
        var tool = Create(execution, durable, options);
        options.MaxWorkspaceBytes = initiallyAdmitted ? 1 : long.MaxValue;
        if (initiallyAdmitted)
            AssertHealthy(execution, await Run(tool, files.Root, durable), files.Root, input.TestProjects, durable);
        else
        {
            AssertSanitized(await Assert.ThrowsAsync<IOException>(() => Run(tool, files.Root, durable)));
            AssertNoDispatch(execution);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BudgetIsPerDiscovery_NotSpentAcrossInvocations(bool durable)
    {
        using var files = new OwnedFiles();
        var input = files.WriteProjects("tests");
        var execution = new RecordingExecution();
        var tool = Create(execution, durable, Options(input.LargestFile, input.TotalBytes));
        for (var i = 0; i < 2; i++)
        {
            execution.Clear();
            AssertHealthy(execution, await Run(tool, files.Root, durable), files.Root, input.TestProjects, durable);
        }
    }

    [Theory, MemberData(nameof(ProfileModes))]
    public async Task PreCancellation_PropagatesWithoutDispatch(string profile, bool durable)
    {
        using var files = new OwnedFiles();
        var input = files.WriteProjects(profile);
        var execution = new RecordingExecution();
        var tool = Create(execution, durable, Options(input.LargestFile, input.TotalBytes - 1));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(tool, files.Root, durable, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertNoDispatch(execution);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitConfiguration_RemainsSeparateFromAutomaticDiscovery(bool durable)
    {
        using var files = new OwnedFiles();
        files.Write("codingagent.json", Encoding.UTF8.GetBytes("{\"test\":[\"test\",\"--nologo\"]}"));
        files.Write("A.csproj", Encoding.UTF8.GetBytes("not XML and larger than the discovery budget"));
        var execution = new RecordingExecution();
        var tool = Create(execution, durable, Options(1024, 1));
        AssertHealthy(execution, await Run(tool, files.Root, durable), files.Root, [], durable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerousAggregateBudget_CannotWidenPerFileLimit(bool durable)
    {
        using var files = new OwnedFiles();
        var input = files.WriteProjects("tests");
        var execution = new RecordingExecution();
        var tool = Create(execution, durable, Options(input.LargestFile - 1, long.MaxValue));
        AssertSanitized(await Assert.ThrowsAsync<IOException>(() => Run(tool, files.Root, durable)));
        AssertNoDispatch(execution);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonProjectContent_IsNotReadOrChargedToDiscovery(bool durable)
    {
        using var files = new OwnedFiles();
        var input = files.WriteProjects("tests");
        files.Write("notes.txt", new byte[4096]);
        var execution = new RecordingExecution();
        var tool = Create(execution, durable, Options(input.LargestFile, input.TotalBytes));
        AssertHealthy(execution, await Run(tool, files.Root, durable), files.Root, input.TestProjects, durable);
    }

    private static AgentOptions Options(int perFile, long aggregate) => new()
    {
        MaxIndexFileBytes = perFile, MaxWorkspaceFileBytes = perFile, MaxWorkspaceBytes = aggregate
    };
    private static DotnetTool Create(RecordingExecution execution, bool durable, AgentOptions options) => durable
        ? new DotnetTool(execution, execution, execution, options) : new DotnetTool(execution, options);
    private static Task<CommandResult> Run(DotnetTool tool, string root, bool durable, CancellationToken token = default) => durable
        ? tool.TestAsync(root, Operation, token) : tool.TestAsync(root, token);
    private static void AssertSanitized(IOException error)
    {
        Assert.Equal(Rejection, error.Message);
        Assert.Null(error.InnerException);
        Assert.Empty(error.Data);
    }
    private static void AssertNoDispatch(RecordingExecution execution)
    {
        Assert.Empty(execution.Commands);
        Assert.Empty(execution.Requests);
        Assert.Equal(0, execution.ShellCalls);
        Assert.Equal(0, execution.FingerprintCalls);
    }
    private static void AssertHealthy(RecordingExecution execution, CommandResult result, string root, string[] projects, bool durable)
    {
        var count = Math.Max(1, projects.Length);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(count, result.TotalTests);
        Assert.Equal(count, result.PassedTests);
        Assert.Equal(0, result.FailedTests);
        Assert.Equal(0, result.SkippedTests);
        Assert.Equal(count, execution.Commands.Count);
        Assert.Equal(durable ? count : 0, execution.Requests.Count);
        Assert.Equal(durable ? count : 0, execution.FingerprintCalls);
        Assert.Equal(durable ? 0 : count, execution.ShellCalls);
        for (var i = 0; i < count; i++)
        {
            string[] arguments = projects.Length == 0 ? ["test", "--nologo"] : ["test", projects[i], "--nologo"];
            Assert.Equal("dotnet", execution.Commands[i].FileName);
            Assert.Equal(root, execution.Commands[i].WorkingDirectory);
            Assert.Equal(arguments, execution.Commands[i].Arguments);
            if (!durable) continue;
            var request = execution.Requests[i];
            Assert.Equal(Operation.NodeKey, request.Context.NodeKey);
            Assert.Equal(Operation.WorkingDirectoryIdentity, request.Context.WorkingDirectoryIdentity);
            Assert.Equal(Operation.WorkspaceId, request.Context.WorkspaceId);
            Assert.Equal(Operation.WorkspaceGeneration, request.Context.WorkspaceGeneration);
            if (projects.Length == 0) Assert.Equal(Operation.ActionKey, request.Context.ActionKey);
            else Assert.StartsWith(Operation.ActionKey + "/project/", request.Context.ActionKey, StringComparison.Ordinal);
            Assert.Equal(DurableReplayClass.Never, request.ReplayClass);
            Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
            Assert.Equal(new string('a', 64), request.WorkspaceFingerprint);
        }
        if (durable) Assert.Equal(count, execution.Requests.Select(r => r.Context.ActionKey).Distinct().Count());
    }
    private sealed class RecordingExecution : IShellTool, IDurableCommandExecutor, IWorkspaceFingerprintProvider
    {
        public List<ShellCommand> Commands { get; } = [];
        public List<DurableCommandRequest> Requests { get; } = [];
        public int ShellCalls { get; private set; }
        public int FingerprintCalls { get; private set; }
        public void Clear() { Commands.Clear(); Requests.Clear(); ShellCalls = FingerprintCalls = 0; }
        private Task<CommandResult> Dispatch(ShellCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new CommandResult
            {
                FileName = "dotnet", Arguments = string.Join(" ", command.Arguments), Status = CommandExecutionStatus.Succeeded,
                ExitCode = 0, StandardOutput = "Passed! Failed: 0, Passed: 1, Skipped: 0, Total: 1"
            });
        }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken token)
        { ShellCalls++; return Dispatch(command); }
        public Task<CommandResult> ExecuteAsync(DurableCommandRequest request, IDurableCommandDispatcher dispatcher, CancellationToken token)
        { Requests.Add(request); return Dispatch(request.Command); }
        public Task<string> ComputeAsync(string root, CancellationToken token)
        { FingerprintCalls++; return Task.FromResult(new string('a', 64)); }
    }
    private sealed class OwnedFiles : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-dotnet-durability-tests"));
        private readonly List<string> _files = [];
        public string Root { get; }
        public OwnedFiles()
        {
            Directory.CreateDirectory(_parent);
            if ((File.GetAttributes(_parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Fixture parent cannot be a link.");
            Root = Path.Combine(_parent, "discovery-byte-budget-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }
        public void Write(string name, byte[] bytes)
        {
            if (name is not ("A.csproj" or "B.csproj" or "notes.txt" or "codingagent.json"))
                throw new InvalidOperationException("Unknown fixture file.");
            var path = Path.Combine(Root, name);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            _files.Add(path);
            stream.Write(bytes);
        }
        public (long TotalBytes, int LargestFile, string[] TestProjects) WriteProjects(string profile)
        {
            Encoding encoding = profile switch
            {
                "utf16" => new UnicodeEncoding(false, true, true),
                "utf32" => new UTF32Encoding(false, true, true),
                _ => new UTF8Encoding(false, true)
            };
            var firstIsTest = profile != "no-tests";
            var secondIsTest = profile is not ("mixed" or "no-tests");
            byte[] Bytes(bool test) => [.. encoding.GetPreamble(), .. encoding.GetBytes(test ? TestXml : NonTestXml)];
            var first = Bytes(firstIsTest);
            var second = Bytes(secondIsTest);
            Write("A.csproj", first);
            Write("B.csproj", second);
            string[] projects = firstIsTest ? secondIsTest ? ["A.csproj", "B.csproj"] : ["A.csproj"] : [];
            return ((long)first.Length + second.Length, Math.Max(first.Length, second.Length), projects);
        }
        public void Dispose()
        {
            var resolved = Path.GetFullPath(Root);
            if (!string.Equals(Path.GetDirectoryName(resolved), _parent, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(_parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing cleanup outside the owned fixture directory.");
            foreach (var file in _files)
            {
                var full = Path.GetFullPath(file);
                if (!string.Equals(Path.GetDirectoryName(full), resolved, StringComparison.OrdinalIgnoreCase) ||
                    (File.GetAttributes(full) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new IOException("Refusing cleanup of an unexpected fixture path.");
                File.Delete(full);
            }
            Directory.Delete(resolved, recursive: false);
        }
    }
}
