using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitAttributeResultAdmissionTests
{
    private static readonly string[] Paths = ["src/A.cs", "src/B.cs"];
    private static readonly string[] NativePaths = ["round612/A.cs", "round612/B.cs", "round612/C.cs"];
    public static TheoryData<string, string> MalformedCases => BuildMalformedCases();
    public static TheoryData<string, string, string> DriverValues => BuildDriverValues();
    public static TheoryData<string, string, bool> SafeCases => BuildSafeCases();
    public static TheoryData<string, string, string> NativeDriverValues => BuildNativeDriverValues();

    [Theory]
    [MemberData(nameof(MalformedCases))]
    public async Task GitAttributeResult_MalformedEvidenceRejectsBeforeMutation(string operation, string kind)
    {
        var shell = new RecordingShell(Malformed(kind));
        var status = await InvokeAsync(new GitTool(shell), operation, "C:/repo", Paths);
        AssertRejected(status, shell.MutationRequests);
        Assert.Single(shell.Commands);
    }

    [Theory]
    [MemberData(nameof(DriverValues))]
    public async Task GitAttributeResult_OnlyExactLowercaseSafeMarkersAreAdmitted(
        string operation, string attribute, string value)
    {
        var output = Complete(Paths).Replace($"{attribute}\0unspecified\0", $"{attribute}\0{value}\0", StringComparison.Ordinal);
        var shell = new RecordingShell(output);
        var status = await InvokeAsync(new GitTool(shell), operation, "C:/repo", Paths);
        AssertRejected(status, shell.MutationRequests);
    }

    [Theory]
    [MemberData(nameof(SafeCases))]
    public async Task GitAttributeResult_CompleteSafeCoverageCanReachBlockedMutation(
        string operation, string value, bool reversed)
    {
        var records = Paths.SelectMany(path => new[] { Triple(path, "filter", value), Triple(path, "merge", value) });
        var shell = new RecordingShell(string.Concat(reversed ? records.Reverse() : records));
        var status = await InvokeAsync(new GitTool(shell), operation, "C:/repo", Paths);
        // Safe admission reaches the adapter, which blocks every physical mutation.
        Assert.Equal(CommandExecutionStatus.Failed, status);
        Assert.Equal(1, shell.MutationRequests);
        Assert.Equal(operation == "object" ? "read-tree" : "add", shell.Commands[^1].Arguments[0]);
    }

    [Theory]
    [InlineData("commit", 46)]
    [InlineData("leased", 46)]
    [InlineData("object", 46)]
    [InlineData("commit", 150000)]
    [InlineData("leased", 150000)]
    [InlineData("object", 150000)]
    public async Task GitAttributeResult_RealGitBoundedCaptureCannotHideDriver(string operation, int limit)
    {
        using var shell = new NativeShell("filter", "evil", limit);
        var full = await shell.InspectAsync(150000);
        Assert.Equal(188, full.StandardOutput.Length);
        Assert.Contains(Triple(NativePaths[1], "filter", "evil"), full.StandardOutput, StringComparison.Ordinal);
        var captured = await shell.InspectAsync(limit);
        if (limit == 46)
        {
            Assert.Equal("round612/A.cs\0\n...[truncated]...\n\0unspecified\0", captured.StandardOutput);
            Assert.DoesNotContain("evil", captured.StandardOutput, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(full.StandardOutput, captured.StandardOutput);
        }

        var status = await InvokeAsync(new GitTool(shell), operation, shell.Repository, NativePaths);
        AssertRejected(status, shell.MutationRequests);
    }

    [Theory]
    [MemberData(nameof(NativeDriverValues))]
    public async Task GitAttributeResult_RealGitPreservesNamedDriverCase(
        string operation, string attribute, string value)
    {
        using var shell = new NativeShell(attribute, value, 150000);
        var output = await shell.InspectAsync(150000);
        Assert.Contains(Triple(NativePaths[1], attribute, value), output.StandardOutput, StringComparison.Ordinal);
        var status = await InvokeAsync(new GitTool(shell), operation, shell.Repository, NativePaths);
        AssertRejected(status, shell.MutationRequests);
    }

    private static string Triple(string path, string attribute, string value = "unspecified") => $"{path}\0{attribute}\0{value}\0";
    private static string Complete(IEnumerable<string> paths) => string.Concat(paths.SelectMany(path =>
        new[] { Triple(path, "filter"), Triple(path, "merge") }));

    private static string Malformed(string kind)
    {
        var full = Complete(Paths);
        return kind switch
        {
            "empty" => string.Empty,
            "nul-only" => "\0",
            "missing-final-nul" => full[..^1],
            "missing-path" => Complete([Paths[0]]),
            "missing-filter" => full.Replace(Triple(Paths[1], "filter"), string.Empty, StringComparison.Ordinal),
            "missing-merge" => full.Replace(Triple(Paths[1], "merge"), string.Empty, StringComparison.Ordinal),
            "duplicate-path" => Complete([Paths[0], Paths[0]]),
            "duplicate-attribute" => full.Replace("merge\0", "filter\0", StringComparison.Ordinal),
            "unexpected-path" => full.Replace(Paths[1], "src/Other.cs", StringComparison.Ordinal),
            "unexpected-attribute" => full.Replace("filter\0", "diff\0", StringComparison.Ordinal),
            "path-case" => full.Replace(Paths[0], "src/a.cs", StringComparison.Ordinal),
            "attribute-case" => full.Replace("filter\0", "FILTER\0", StringComparison.Ordinal),
            "empty-path" => full.Replace(Paths[0], string.Empty, StringComparison.Ordinal),
            "empty-attribute" => full.Replace("filter\0", "\0", StringComparison.Ordinal),
            "empty-value" => full.Replace("unspecified\0", "\0", StringComparison.Ordinal),
            "leading-nul" => "\0" + full,
            "extra-nul" => full + "\0",
            "whitespace-suffix" => full + "\n",
            "missing-separator" => full.Replace("\0merge", "merge", StringComparison.Ordinal),
            "diagnostic-prefix" => "...[truncated]..." + full,
            _ => throw new ArgumentException("Unknown malformed case.", nameof(kind))
        };
    }

    private static TheoryData<string, string> BuildMalformedCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var operation in new[] { "commit", "leased", "object" })
        foreach (var kind in new[] { "empty", "nul-only", "missing-final-nul", "missing-path", "missing-filter", "missing-merge",
            "duplicate-path", "duplicate-attribute", "unexpected-path", "unexpected-attribute", "path-case", "attribute-case",
            "empty-path", "empty-attribute", "empty-value", "leading-nul", "extra-nul", "whitespace-suffix", "missing-separator", "diagnostic-prefix" })
            data.Add(operation, kind);
        return data;
    }

    private static TheoryData<string, string, string> BuildDriverValues()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var operation in new[] { "commit", "leased", "object" })
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var value in new[] { "UNSET", "UNSPECIFIED", "Unset", "Unspecified", "set", "evil", "unset ", " unspecified" })
            data.Add(operation, attribute, value);
        return data;
    }

    private static TheoryData<string, string, bool> BuildSafeCases()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var operation in new[] { "commit", "leased", "object" })
        foreach (var value in new[] { "unspecified", "unset" })
        foreach (var reversed in new[] { false, true })
            data.Add(operation, value, reversed);
        return data;
    }

    private static TheoryData<string, string, string> BuildNativeDriverValues()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var operation in new[] { "commit", "leased", "object" })
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var value in new[] { "UNSET", "Unspecified" })
            data.Add(operation, attribute, value);
        return data;
    }

    private static void AssertRejected(CommandExecutionStatus status, int mutations) =>
        Assert.True(status == CommandExecutionStatus.Rejected && mutations == 0,
            $"Unsafe attribute evidence admission: status={status}; mutationRequests={mutations}.");

    private static async Task<CommandExecutionStatus> InvokeAsync(
        GitTool tool, string operation, string root, IReadOnlyCollection<string> paths)
    {
        await using var lease = new ActiveLease();
        return operation switch
        {
            "commit" => (await tool.CommitAsync(root, "fixture only", paths, CancellationToken.None)).Status,
            "leased" => (await tool.CommitAsync(root, "fixture only", paths, lease, CancellationToken.None)).Status,
            "object" => (await tool.CreateCommitObjectAsync(root, "fixture only", paths,
                new string('a', 40), lease, CancellationToken.None)).Status,
            _ => throw new ArgumentException("Unknown operation.", nameof(operation))
        };
    }

    private sealed class ActiveLease : IProjectLockLease
    {
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private class RecordingShell(string output) : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public int MutationRequests { get; private set; }
        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Add(command);
            Assert.Equal("git", command.FileName);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            if (command.Arguments[0] == "check-attr")
                return await ReadAsync(command, cancellationToken);
            MutationRequests++;
            return new CommandResult { Status = CommandExecutionStatus.Failed, ExitCode = 97,
                StandardError = "Fixture blocked all physical mutation dispatch." };
        }
        protected virtual Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = output });
    }

    private sealed class NativeShell : RecordingShell, IDisposable
    {
        private readonly string _file;
        private readonly string _content;
        private readonly int _limit;
        public string Repository { get; } = RepositoryTestPaths.FindRepositoryRoot();
        public NativeShell(string attribute, string value, int limit) : base(string.Empty)
        {
            _limit = limit;
            _file = Path.Combine(Path.GetTempPath(), $"git-attribute-result-{Guid.NewGuid():N}.attributes");
            _content = $"\"/{NativePaths[1]}\" {attribute}={value}\n";
            // Only one owned external attribute file; no driver or repository is created.
            using var stream = new FileStream(_file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(_content);
        }
        public Task<CommandResult> InspectAsync(int limit) => CaptureAsync(
            new ShellCommand("git", ["check-attr", "-z", "filter", "merge", "--", .. NativePaths], Repository,
                Timeout: TimeSpan.FromSeconds(15), EnvironmentVariables: GitCommandEnvironmentPolicy.CreateEnvironment(),
                ClearInheritedEnvironment: true), limit, CancellationToken.None);
        protected override Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken cancellationToken) =>
            CaptureAsync(command, _limit, cancellationToken);
        private async Task<CommandResult> CaptureAsync(ShellCommand command, int limit, CancellationToken cancellationToken)
        {
            Assert.Equal(new[] { "check-attr", "-z", "filter", "merge", "--" }, command.Arguments.Take(5));
            Assert.Equal(NativePaths, command.Arguments.Skip(5));
            var environment = new Dictionary<string, string?>();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                environment[key] = Environment.GetEnvironmentVariable(key);
            foreach (var pair in command.EnvironmentVariables!) environment[pair.Key] = pair.Value;
            // Exercise the real bounded process capture, not a simulated truncation.
            // The override is command-line-only and only on this read-only test process.
            var runner = new ProcessRunner(new AgentOptions { MaxCommandOutputLength = limit });
            var result = await runner.RunAsync(new ProcessInvocation("git",
                ["-c", $"core.attributesFile={_file}", .. command.Arguments], Repository, environment, true),
                command with { Timeout = TimeSpan.FromSeconds(15) }, null, cancellationToken);
            Assert.True(result.IsSuccess, $"Native read-only fixture failed: {result.Status}; {result.StandardError}");
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(string.Empty, result.StandardError);
            return result;
        }
        public void Dispose()
        {
            Assert.Equal(_content, File.ReadAllText(_file));
            File.Delete(_file); // Only the exact CreateNew-owned file; never any directory or Git metadata.
        }
    }
}
