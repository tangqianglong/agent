using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitDirectoryCommitAdmissionTests
{
    private const string DirectoryPath = "src/CodingAgent.Domain/Models";
    private const string FilePath = DirectoryPath + "/AgentRun.cs";
    public static TheoryData<string, string, string> NativeDirectories => BuildNativeDirectories();
    public static TheoryData<string, string> DirectoryVariants => Cases("forward", "backslash", "trailing-forward", "trailing-backslash", "duplicate-separator", "mixed-file");
    public static TheoryData<string, string> FileSelections => Cases("existing", "missing", "mixed");
    public static TheoryData<string, string> InvalidMetadata => Cases("nul-path", "overlong-path", "nul-root");

    [Theory]
    [MemberData(nameof(NativeDirectories))]
    public async Task GitDirectoryCommit_NativeDirectoryInspectionDoesNotAuthorizeDescendant(
        string operation, string directory, string attribute)
    {
        using var shell = new NativeShell(attribute);
        Assert.True(Directory.Exists(Path.Combine(shell.Repository, directory)));
        Assert.True(File.Exists(Path.Combine(shell.Repository, FilePath)));
        // Real Git proves both facts independently of the public admission code:
        // the literal directory selects the tracked child, but check-attr on the
        // directory does not inspect the child's configured attribute.
        var selected = await shell.ListTrackedAsync(directory);
        Assert.Contains(FilePath + "\0", selected, StringComparison.Ordinal);
        var direct = await shell.InspectAsync(directory);
        Assert.Equal(SafeAttributes([directory]), direct);
        var child = await shell.InspectAsync(FilePath);
        Assert.Contains($"{FilePath}\0{attribute}\0round613-denied-driver\0", child, StringComparison.Ordinal);

        var status = await InvokeAsync(shell, operation, shell.Repository, [directory]);

        AssertRejected(status, shell, 0);
        Assert.Empty(shell.Commands);
    }

    [Theory]
    [MemberData(nameof(DirectoryVariants))]
    public async Task GitDirectoryCommit_ExistingDirectoryFormsHaveNoShellDispatch(string operation, string variant)
    {
        var root = RepositoryTestPaths.FindRepositoryRoot();
        Assert.True(Directory.Exists(Path.Combine(root, DirectoryPath)));
        string[] paths = variant switch
        {
            "backslash" => [DirectoryPath.Replace('/', '\\')],
            "trailing-forward" => [DirectoryPath + "/"],
            "trailing-backslash" => [DirectoryPath.Replace('/', '\\') + "\\"],
            "duplicate-separator" => [DirectoryPath.Replace("/", "//", StringComparison.Ordinal)],
            "mixed-file" => [FilePath, DirectoryPath],
            _ => [DirectoryPath]
        };
        var shell = new RecordingShell();
        var status = await InvokeAsync(shell, operation, root, paths);
        AssertRejected(status, shell, 0);
        Assert.Empty(shell.Commands);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("leased")]
    [InlineData("object")]
    public async Task GitDirectoryCommit_FileChangedDuringAttributeInspectionCannotReachMutation(string operation)
    {
        using var target = new OwnedPath();
        var shell = new RecordingShell { AfterAttributes = target.BecomeDirectory };
        var status = await InvokeAsync(shell, operation, target.Root, [target.RelativePath]);
        AssertRejected(status, shell, 0);
        Assert.Equal("check-attr", Assert.Single(shell.Commands).Arguments[0]);
    }

    [Theory]
    [InlineData("leased")]
    [InlineData("object")]
    public async Task GitDirectoryCommit_FileChangedDuringLeaseCheckCannotReachMutation(string operation)
    {
        using var target = new OwnedPath();
        var shell = new RecordingShell();
        var status = await InvokeAsync(shell, operation, target.Root, [target.RelativePath], target.BecomeDirectory);
        AssertRejected(status, shell, 0);
        Assert.Equal("check-attr", Assert.Single(shell.Commands).Arguments[0]);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("leased")]
    [InlineData("object")]
    public async Task GitDirectoryCommit_FileChangedAfterFirstMutationCannotReachRecursiveNextMutation(string operation)
    {
        using var target = new OwnedPath();
        var shell = new RecordingShell { AllowedMutations = 1, AfterFirstMutation = target.BecomeDirectory };
        var status = await InvokeAsync(shell, operation, target.Root, [target.RelativePath]);
        AssertRejected(status, shell, 1);
        Assert.Equal(operation == "object" ? "read-tree" : "add", shell.Commands[^1].Arguments[0]);
        Assert.DoesNotContain(shell.Commands, c => c.Arguments[0] == (operation == "object" ? "add" : "commit"));
    }

    [Theory]
    [MemberData(nameof(FileSelections))]
    public async Task GitDirectoryCommit_ExplicitExistingAndMissingLeavesKeepLiteralMutationContract(string operation, string selection)
    {
        var root = RepositoryTestPaths.FindRepositoryRoot();
        var missing = DirectoryPath + $"/round613-missing-{Guid.NewGuid():N}.cs";
        Assert.True(File.Exists(Path.Combine(root, FilePath)));
        Assert.False(File.Exists(Path.Combine(root, missing)));
        Assert.False(Directory.Exists(Path.Combine(root, missing)));
        string[] paths = selection switch
        {
            "existing" => [FilePath], "missing" => [missing], _ => [FilePath, missing]
        };
        var shell = new RecordingShell { AllowedMutations = int.MaxValue };
        var status = await InvokeAsync(shell, operation, root, paths);
        Assert.Equal(CommandExecutionStatus.Succeeded, status);
        var add = Assert.Single(shell.Commands, c => c.Arguments[0] == "add");
        Assert.Equal(new[] { "add", "--" }.Concat(paths.Select(p => $":(literal){p}")), add.Arguments);
        if (operation != "object")
        {
            var commit = Assert.Single(shell.Commands, c => c.Arguments[0] == "commit");
            Assert.Equal(new[] { "commit", "-m", "fixture only", "--" }.Concat(paths.Select(p => $":(literal){p}")), commit.Arguments);
        }
    }

    [Theory]
    [MemberData(nameof(InvalidMetadata))]
    public async Task GitDirectoryCommit_InvalidMetadataPathDoesNotMasqueradeAsDeletedLeaf(string operation, string kind)
    {
        var root = kind == "nul-root" ? "invalid\0root" : RepositoryTestPaths.FindRepositoryRoot();
        var path = kind switch
        {
            "nul-path" => "invalid\0file.cs",
            "overlong-path" => new string('x', 40000),
            _ => "file.cs"
        };
        var shell = new RecordingShell();
        var status = await InvokeAsync(shell, operation, root, [path]);
        AssertRejected(status, shell, 0);
        Assert.Empty(shell.Commands);
    }

    private static TheoryData<string, string> Cases(params string[] variants)
    {
        var data = new TheoryData<string, string>();
        foreach (var operation in new[] { "commit", "leased", "object" })
        foreach (var variant in variants) data.Add(operation, variant);
        return data;
    }

    private static TheoryData<string, string, string> BuildNativeDirectories()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var operation in new[] { "commit", "leased", "object" })
        foreach (var directory in new[] { "src/CodingAgent.Domain", DirectoryPath })
        foreach (var attribute in new[] { "filter", "merge" }) data.Add(operation, directory, attribute);
        return data;
    }

    private static void AssertRejected(CommandExecutionStatus status, RecordingShell shell, int allowedMutations) =>
        Assert.True(status == CommandExecutionStatus.Rejected && shell.MutationRequests == allowedMutations,
            $"Directory/metadata admission: status={status}; mutationRequests={shell.MutationRequests}; allowed={allowedMutations}.");

    private static async Task<CommandExecutionStatus> InvokeAsync(
        IShellTool shell, string operation, string root, IReadOnlyCollection<string> paths, Action? onLease = null)
    {
        var tool = new GitTool(shell);
        await using var lease = new ActiveLease(onLease);
        return operation switch
        {
            "commit" => (await tool.CommitAsync(root, "fixture only", paths, CancellationToken.None)).Status,
            "leased" => (await tool.CommitAsync(root, "fixture only", paths, lease, CancellationToken.None)).Status,
            "object" => (await tool.CreateCommitObjectAsync(root, "fixture only", paths,
                new string('a', 40), lease, CancellationToken.None)).Status,
            _ => throw new ArgumentException("Unknown operation.", nameof(operation))
        };
    }

    private static string SafeAttributes(IEnumerable<string> paths) => string.Concat(paths.SelectMany(path =>
        new[] { $"{path}\0filter\0unspecified\0", $"{path}\0merge\0unspecified\0" }));

    private sealed class ActiveLease(Action? onFirstCheck) : IProjectLockLease
    {
        private bool _checked;
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_checked) { _checked = true; onFirstCheck?.Invoke(); }
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private class RecordingShell : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public int MutationRequests { get; private set; }
        public int AllowedMutations { get; init; }
        public Action? AfterAttributes { get; init; }
        public Action? AfterFirstMutation { get; init; }
        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            Commands.Add(command);
            if (command.Arguments[0] == "check-attr")
            {
                var result = await ReadAttributesAsync(command, cancellationToken);
                AfterAttributes?.Invoke();
                return result;
            }
            MutationRequests++;
            if (MutationRequests > AllowedMutations)
                return new CommandResult { Status = CommandExecutionStatus.Failed, ExitCode = 97,
                    StandardError = "Fixture blocked physical mutation dispatch." };
            if (MutationRequests == 1) AfterFirstMutation?.Invoke();
            return new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0,
                StandardOutput = command.Arguments[0] switch
                { "write-tree" => new string('b', 40), "commit-tree" => new string('c', 40), _ => string.Empty } };
        }
        protected virtual Task<CommandResult> ReadAttributesAsync(ShellCommand command, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0,
                StandardOutput = SafeAttributes(command.Arguments.Skip(5)) });
    }

    private sealed class NativeShell : RecordingShell, IDisposable
    {
        private readonly OwnedPath _attributes;
        public string Repository { get; } = RepositoryTestPaths.FindRepositoryRoot();
        public NativeShell(string attribute) => _attributes = new OwnedPath($"\"/{FilePath}\" {attribute}=round613-denied-driver\n");
        public Task<string> InspectAsync(string path) => ReadNativeAsync(["check-attr", "-z", "filter", "merge", "--", path], CancellationToken.None);
        public Task<string> ListTrackedAsync(string path) => ReadNativeAsync(["ls-files", "--cached", "-z", "--", $":(literal){path}"], CancellationToken.None);
        protected override async Task<CommandResult> ReadAttributesAsync(ShellCommand command, CancellationToken cancellationToken) =>
            new() { Status = CommandExecutionStatus.Succeeded, ExitCode = 0,
                StandardOutput = await ReadNativeAsync(command.Arguments, cancellationToken) };
        private async Task<string> ReadNativeAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Assert.Contains(arguments[0], new[] { "check-attr", "ls-files" });
            var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
            var environment = new Dictionary<string, string?>();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                environment[key] = Environment.GetEnvironmentVariable(key);
            foreach (var pair in policy) environment[pair.Key] = pair.Value;
            var command = new ShellCommand("git", arguments, Repository, Timeout: TimeSpan.FromSeconds(15),
                EnvironmentVariables: policy, ClearInheritedEnvironment: true);
            // Read-only test adapter only: never widen production capability policy.
            var result = await new ProcessRunner(new AgentOptions()).RunAsync(
                new ProcessInvocation("git", ["-c", $"core.attributesFile={_attributes.FullPath}", .. arguments],
                    Repository, environment, true), command, null, cancellationToken);
            Assert.True(result.IsSuccess, $"Native fixture failed: {result.Status}; {result.StandardError}");
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(string.Empty, result.StandardError);
            return result.StandardOutput;
        }
        public void Dispose() => _attributes.Dispose();
    }

    private sealed class OwnedPath : IDisposable
    {
        private readonly string _content;
        private bool _directory;
        public string Root { get; } = Path.GetFullPath(Path.GetTempPath());
        public string RelativePath { get; } = $"git-commit-kind-{Guid.NewGuid():N}.fixture";
        public string FullPath => Path.GetFullPath(Path.Combine(Root, RelativePath));
        public OwnedPath(string content = "round613-owned-fixture\n")
        {
            _content = content;
            Assert.True(Directory.Exists(Root));
            using var stream = new FileStream(FullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(_content);
        }
        public void BecomeDirectory()
        {
            Assert.False(_directory);
            VerifyOwnedTarget();
            Assert.Equal(_content, File.ReadAllText(FullPath));
            File.Delete(FullPath);
            Directory.CreateDirectory(FullPath);
            _directory = true;
        }
        private void VerifyOwnedTarget()
        {
            Assert.Equal(RelativePath, Path.GetRelativePath(Root, FullPath));
            Assert.Equal(FileAttributes.Normal & FileAttributes.ReparsePoint,
                File.GetAttributes(FullPath) & FileAttributes.ReparsePoint);
        }
        public void Dispose()
        {
            VerifyOwnedTarget();
            if (_directory)
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(FullPath));
                Directory.Delete(FullPath, recursive: false); // Exact owned empty target only; never recursive or Git metadata.
            }
            else
            {
                Assert.Equal(_content, File.ReadAllText(FullPath));
                File.Delete(FullPath);
            }
        }
    }
}
