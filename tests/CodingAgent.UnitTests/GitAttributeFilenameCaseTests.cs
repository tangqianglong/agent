using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitAttributeFilenameCaseTests(ITestOutputHelper output)
{
    private const string Driver = "round615-denied-driver";
    private const string Pattern = "(^|[[:space:]])[-!]?(filter|merge)(=[^[:space:]]+)?([[:space:]]|$)";
    private static readonly string[] OriginalPathspecs = [".gitattributes", ":(glob)**/.gitattributes"];
    private static readonly string[] CaseInsensitivePathspecs = [":(icase).gitattributes", ":(glob,icase)**/.gitattributes"];
    public static TheoryData<string, string, string> Drivers => DriverCases();
    public static TheoryData<string, string> SafeFiles => SafeCases();

    [Theory]
    [MemberData(nameof(Drivers))]
    public async Task GitAttributeFilename_DriverCannotEscapePublicHeadScan(
        string attribute, string location, string filename)
    {
        using var fixture = new Fixture(location, filename, $"*.cs {attribute}={Driver}\n");
        var attributes = await fixture.CheckAttributesAsync();
        var lookupRecognizesFile = fixture.LowercaseFileExists;
        Assert.Contains($"{fixture.ProbePath}\0{attribute}\0{(lookupRecognizesFile ? Driver : "unspecified")}\0",
            attributes.StandardOutput, StringComparison.Ordinal);
        var original = await fixture.GrepAsync(OriginalPathspecs);
        Assert.Equal(filename == ".gitattributes" ? 0 : 1, original.ExitCode);
        if (original.ExitCode == 1) Assert.Equal(string.Empty, original.StandardOutput);
        var insensitive = await fixture.GrepAsync(CaseInsensitivePathspecs);
        Assert.Equal(0, insensitive.ExitCode);
        Assert.Contains(Driver, insensitive.StandardOutput, StringComparison.Ordinal);
        output.WriteLine($"Native preconditions passed: filesystem lookup={lookupRecognizesFile}; " +
            $"effective driver={attributes.StandardOutput.Replace('\0', '|')}; " +
            $"old pathspec exit={original.ExitCode}; icase exit={insensitive.ExitCode}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        // Reject case variants on every host, including repositories that may later
        // be checked out on a case-insensitive filesystem. Do not change core.ignoreCase.
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal(0, fixture.PublicGrepResult!.ExitCode);
        fixture.AssertOnlySafetyCommands();
    }

    [Theory]
    [MemberData(nameof(SafeFiles))]
    public async Task GitAttributeFilename_SafeCaseVariantRemainsAdmissible(string location, string filename)
    {
        using var fixture = new Fixture(location, filename, "*.cs text\n");
        var attributes = await fixture.CheckAttributesAsync();
        Assert.Equal($"{fixture.ProbePath}\0filter\0unspecified\0{fixture.ProbePath}\0merge\0unspecified\0",
            attributes.StandardOutput);
        Assert.Equal(1, (await fixture.GrepAsync(OriginalPathspecs)).ExitCode);
        Assert.Equal(1, (await fixture.GrepAsync(CaseInsensitivePathspecs)).ExitCode);
        output.WriteLine($"Native safe preconditions passed: filesystem lookup={fixture.LowercaseFileExists}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(1, fixture.PublicGrepResult!.ExitCode);
        fixture.AssertOnlySafetyCommands();
    }

    private static TheoryData<string, string, string> DriverCases()
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var location in new[] { "root", "nested" })
        foreach (var filename in new[] { ".gitattributes", ".GITATTRIBUTES", ".GiTaTtRiBuTeS" })
            cases.Add(attribute, location, filename);
        return cases;
    }

    private static TheoryData<string, string> SafeCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var location in new[] { "root", "nested" })
        foreach (var filename in new[] { ".gitattributes", ".GITATTRIBUTES", ".GiTaTtRiBuTeS" })
            cases.Add(location, filename);
        return cases;
    }

    private sealed class Fixture : IShellTool, IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly string _name = "round615-git-attribute-case-" + Guid.NewGuid().ToString("N");
        private readonly string _container;
        private readonly string _contentRoot;
        private readonly string _attributeDirectory;
        private readonly string _file;
        private readonly byte[] _content;
        private readonly List<ShellCommand> _commands = [];
        public string Root { get; }
        public string ProbePath { get; }
        public bool LowercaseFileExists => File.Exists(Path.Combine(_attributeDirectory, ".gitattributes"));
        public CommandResult? PublicGrepResult { get; private set; }

        public Fixture(string location, string filename, string content)
        {
            Assert.Contains(location, new[] { "root", "nested" });
            Assert.Contains(filename, new[] { ".gitattributes", ".GITATTRIBUTES", ".GiTaTtRiBuTeS" });
            _container = Path.GetFullPath(Path.Combine(_parent, _name));
            Assert.Equal(_name, Path.GetRelativePath(_parent, _container));
            Assert.False(Directory.Exists(_container));
            Assert.False(File.Exists(_container));
            Root = Path.Combine(_container, "empty-worktree");
            _contentRoot = Path.Combine(_container, "content");
            _attributeDirectory = location == "root" ? _contentRoot : Path.Combine(_contentRoot, "nested");
            _file = Path.Combine(_attributeDirectory, filename);
            ProbePath = (location == "root" ? "" : "nested/") + "round615-native-probe.cs";
            _content = Encoding.UTF8.GetBytes(content);
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(_attributeDirectory);
            using var stream = new FileStream(_file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(_content);
        }

        public async Task<CommandResult> CheckAttributesAsync()
        {
            // Read existing metadata only: no init, index/object writes or checkout.
            // Explicit work-tree substitution is confined to this native test adapter.
            var metadata = await ReadGitAsync(RepositoryTestPaths.FindRepositoryRoot(), ["rev-parse", "--absolute-git-dir"]);
            Assert.Equal(0, metadata.ExitCode);
            var gitDirectory = metadata.StandardOutput.Trim();
            Assert.True(Path.IsPathFullyQualified(gitDirectory));
            Assert.True(Directory.Exists(gitDirectory));
            var attributes = await ReadGitAsync(_contentRoot,
                [$"--git-dir={gitDirectory}", $"--work-tree={_contentRoot}", "check-attr", "-z", "filter", "merge", "--", ProbePath]);
            Assert.Equal(0, attributes.ExitCode);
            return attributes;
        }

        public Task<CommandResult> GrepAsync(IReadOnlyList<string> pathspecs) => ReadGitAsync(_contentRoot,
            ["grep", "--no-index", "-a", "-n", "-E", Pattern, "--", .. pathspecs]);

        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            _commands.Add(command);
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--show-toplevel" }))
                return Success(Root);
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--git-common-dir" }))
                return Success(Path.Combine(Root, "absent-common-directory"));
            if (command.Arguments.SequenceEqual(new[] { "ls-tree", "-z", "--name-only", "HEAD", "--",
                    ":(top,literal).coding-agent-workspace.json" }))
                return Success(string.Empty);
            Assert.Equal(9, command.Arguments.Count);
            Assert.Equal(new[] { "grep", "-a", "-n", "-E", Pattern, "HEAD", "--" }, command.Arguments.Take(7));
            var pathspecs = command.Arguments.Skip(7).ToArray();
            Assert.True(pathspecs.SequenceEqual(OriginalPathspecs) || pathspecs.SequenceEqual(CaseInsensitivePathspecs));
            // Preserve the exact production options and pathspecs. Only replace the
            // HEAD content source with no-index reads of the owned fixture tree.
            // This is not a native HEAD-tree/checkout acceptance test.
            PublicGrepResult = await GrepAsync(pathspecs);
            return PublicGrepResult;
        }

        private static async Task<CommandResult> ReadGitAsync(string directory, IReadOnlyList<string> arguments)
        {
            var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
            var environment = new Dictionary<string, string?>();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                environment[key] = Environment.GetEnvironmentVariable(key);
            foreach (var pair in policy) environment[pair.Key] = pair.Value;
            var command = new ShellCommand("git", arguments, directory, Timeout: TimeSpan.FromSeconds(15),
                EnvironmentVariables: policy, ClearInheritedEnvironment: true);
            var result = await new ProcessRunner(new AgentOptions()).RunAsync(
                new ProcessInvocation("git", arguments, directory, environment, true), command, null, CancellationToken.None);
            Assert.Equal(string.Empty, result.StandardError);
            Assert.True(result.Status is CommandExecutionStatus.Succeeded or CommandExecutionStatus.Failed,
                $"Unexpected native fixture result: {result.Status}.");
            Assert.Contains(result.ExitCode, new int?[] { 0, 1 });
            return result;
        }

        private static CommandResult Success(string output) => new()
        {
            Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = output
        };

        public void AssertOnlySafetyCommands() => Assert.Equal(
            new[] { "rev-parse", "ls-tree", "rev-parse", "grep" }, _commands.Select(c => c.Arguments[0]));

        public void Dispose()
        {
            Assert.Equal(_name, Path.GetRelativePath(_parent, Path.GetFullPath(_container)));
            var directories = new[] { _container, Root, _contentRoot, _attributeDirectory }.Distinct().ToArray();
            foreach (var directory in directories)
            {
                Assert.True(directory == _container || Path.GetRelativePath(_container, directory) is "empty-worktree" or "content" or "content/nested" or "content\\nested");
                Assert.Equal((FileAttributes)0, File.GetAttributes(directory) & FileAttributes.ReparsePoint);
            }
            Assert.Equal(new[] { Root, _contentRoot }.Order(), Directory.EnumerateFileSystemEntries(_container).Order());
            Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
            if (_attributeDirectory != _contentRoot)
                Assert.Equal(new[] { _attributeDirectory }, Directory.EnumerateFileSystemEntries(_contentRoot));
            Assert.Equal(new[] { _file }, Directory.EnumerateFileSystemEntries(_attributeDirectory));
            Assert.Equal((FileAttributes)0, File.GetAttributes(_file) & FileAttributes.ReparsePoint);
            Assert.Equal(_content, File.ReadAllBytes(_file));
            File.Delete(_file); // Exact CreateNew-owned attribute file, never user files or Git metadata.
            foreach (var directory in directories.OrderByDescending(path => path.Length))
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
                Directory.Delete(directory, recursive: false); // Known owned empty directories only.
            }
        }
    }
}
