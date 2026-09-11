using System.Diagnostics;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class GitAttributePathAdmissionTests
{
    public static TheoryData<string, string, string> RiskyPaths => BuildRiskyPaths();
    public static TheoryData<string, string> LiteralPaths => BuildLiteralPaths();

    [Theory]
    [MemberData(nameof(RiskyPaths))]
    public async Task GitAttributePath_RiskyExactPathIsRejectedBeforeAnyMutationRequest(
        string operation, string attribute, string path)
    {
        using var shell = new NativeAttributeShell(path, attribute);
        // Real Git, not a parser mock, establishes that this fixture applies to the
        // pathname but not to the accidentally prefixed name. No driver is installed.
        var direct = await shell.InspectAsync(path);
        Assert.Contains($"{path}\0{attribute}\0round611-denied-driver\0", direct, StringComparison.Ordinal);
        var prefixed = await shell.InspectAsync($":(literal){path}");
        Assert.DoesNotContain("round611-denied-driver", prefixed, StringComparison.Ordinal);

        var status = await InvokeAsync(new GitTool(shell), operation, shell.Repository, [path]);

        Assert.True(status == CommandExecutionStatus.Rejected && shell.MutationRequests == 0,
            $"Unsafe attribute admission: status={status}; mutation requests={shell.MutationRequests}; " +
            "all physical mutations were blocked by the test shell.");
        var query = Assert.Single(shell.Commands);
        Assert.Equal(new[] { "check-attr", "-z", "filter", "merge", "--", path }, query.Arguments);
        AssertSafeEnvironment(query);
    }

    [Theory]
    [MemberData(nameof(LiteralPaths))]
    public async Task GitAttributePath_UsesPathnamesForInspectionAndLiteralPathspecsForMutations(
        string operation, string input)
    {
        var shell = new RecordingShell();
        var normalized = input.Replace('\\', '/');
        var status = await InvokeAsync(new GitTool(shell), operation, "C:/repo", [input, input]);

        Assert.Equal(CommandExecutionStatus.Succeeded, status);
        Assert.Equal(new[] { "check-attr", "-z", "filter", "merge", "--", normalized }, shell.Commands[0].Arguments);
        var add = Assert.Single(shell.Commands, command => command.Arguments[0] == "add");
        Assert.Equal(new[] { "add", "--", $":(literal){normalized}" }, add.Arguments);
        if (operation != "object")
        {
            var commit = Assert.Single(shell.Commands, command => command.Arguments[0] == "commit");
            Assert.Equal(new[] { "commit", "-m", "fixture only", "--", $":(literal){normalized}" }, commit.Arguments);
        }
        else
        {
            Assert.Equal(new[] { "check-attr", "read-tree", "add", "write-tree", "commit-tree" },
                shell.Commands.Select(command => command.Arguments[0]));
        }
        Assert.All(shell.Commands, AssertSafeEnvironment);
    }

    [Theory]
    [InlineData("commit", "unset")]
    [InlineData("leased", "unset")]
    [InlineData("object", "unset")]
    [InlineData("commit", "unspecified")]
    [InlineData("leased", "unspecified")]
    [InlineData("object", "unspecified")]
    public async Task GitAttributePath_PreservesSafeAttributeAdmission(string operation, string value)
    {
        var shell = new RecordingShell(value);
        var status = await InvokeAsync(new GitTool(shell), operation, "C:/repo", ["src/A.cs", "tests/B.cs"]);
        Assert.Equal(CommandExecutionStatus.Succeeded, status);
        Assert.Contains(shell.Commands, command => command.Arguments[0] == "add");
    }

    [Theory]
    [InlineData("commit", "../outside.cs")]
    [InlineData("leased", "../outside.cs")]
    [InlineData("object", "../outside.cs")]
    [InlineData("commit", ".coding-agent-workspace.json")]
    [InlineData("leased", ".coding-agent-workspace.json")]
    [InlineData("object", ".coding-agent-workspace.json")]
    public async Task GitAttributePath_InvalidOrReservedPathStillHasNoDispatch(string operation, string path)
    {
        var shell = new RecordingShell();
        var status = await InvokeAsync(new GitTool(shell), operation, "C:/repo", [path]);
        Assert.Equal(CommandExecutionStatus.Rejected, status);
        Assert.Empty(shell.Commands);
    }

    private static TheoryData<string, string, string> BuildRiskyPaths()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var operation in new[] { "commit", "leased", "object" })
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var path in new[] { "round611-target.cs", "round611-target/A.cs", "round611 target.cs", "round611-中文.cs" })
            data.Add(operation, attribute, path);
        return data;
    }

    private static TheoryData<string, string> BuildLiteralPaths()
    {
        var data = new TheoryData<string, string>();
        foreach (var operation in new[] { "commit", "leased", "object" })
        foreach (var path in new[] { "src/A.cs", "src\\A.cs", "--option.cs", "[ab]*.cs", "space name.cs", "中文.cs" })
            data.Add(operation, path);
        return data;
    }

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
            _ => throw new ArgumentException("Unknown test operation.", nameof(operation))
        };
    }

    private static void AssertSafeEnvironment(ShellCommand command)
    {
        Assert.Equal("git", command.FileName);
        Assert.True(command.ClearInheritedEnvironment);
        Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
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

    private sealed class RecordingShell(string safeValue = "unspecified") : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Add(command);
            var output = command.Arguments[0] switch
            {
                "check-attr" => string.Concat(command.Arguments.Skip(5).SelectMany(path =>
                    new[] { $"{path}\0filter\0{safeValue}\0", $"{path}\0merge\0{safeValue}\0" })),
                "write-tree" => new string('b', 40),
                "commit-tree" => new string('c', 40),
                _ => string.Empty
            };
            return Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = output
            });
        }
    }

    private sealed class NativeAttributeShell : IShellTool, IDisposable
    {
        private readonly string _attributesFile;
        private readonly string _attributesContent;
        public string Repository { get; } = RepositoryTestPaths.FindRepositoryRoot();
        public List<ShellCommand> Commands { get; } = [];
        public int MutationRequests { get; private set; }

        public NativeAttributeShell(string path, string attribute)
        {
            // A tiny external attributes fixture, not a new checkout/index/repository.
            // Only the read-only test adapter overrides core.attributesFile. Production
            // GitCommandEnvironmentPolicy and the actual repository are never modified.
            _attributesFile = Path.Combine(Path.GetTempPath(), $"git-attribute-admission-{Guid.NewGuid():N}.attributes");
            _attributesContent = $"\"/{path}\" {attribute}=round611-denied-driver\n";
            using var stream = new FileStream(_attributesFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(_attributesContent);
        }

        public Task<string> InspectAsync(string path) => ReadAttributesAsync(
            new ShellCommand("git", ["check-attr", "-z", "filter", "merge", "--", path], Repository,
                EnvironmentVariables: GitCommandEnvironmentPolicy.CreateEnvironment(), ClearInheritedEnvironment: true),
            CancellationToken.None);

        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            AssertSafeEnvironment(command);
            if (command.Arguments[0] != "check-attr")
            {
                MutationRequests++;
                return new CommandResult
                {
                    Status = CommandExecutionStatus.Failed, ExitCode = 97,
                    StandardError = "Fixture blocked all physical mutation dispatch."
                };
            }
            return new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded, ExitCode = 0,
                StandardOutput = await ReadAttributesAsync(command, cancellationToken)
            };
        }

        private async Task<string> ReadAttributesAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            AssertSafeEnvironment(command);
            Assert.Equal(Repository, command.WorkingDirectory);
            Assert.Equal(new[] { "check-attr", "-z", "filter", "merge", "--" }, command.Arguments.Take(5));
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = Repository, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.Environment.Clear();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
            foreach (var pair in command.EnvironmentVariables!)
                if (pair.Value is not null) start.Environment[pair.Key] = pair.Value;
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add($"core.attributesFile={_attributesFile}");
            foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Git fixture process did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            Assert.Equal(0, process.ExitCode);
            Assert.Equal(string.Empty, await error);
            return await output;
        }

        public void Dispose()
        {
            // Remove only the exact CreateNew-owned fixture. No directory/metadata deletion.
            Assert.Equal(_attributesContent, File.ReadAllText(_attributesFile));
            File.Delete(_attributesFile);
        }
    }
}
