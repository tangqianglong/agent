using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitAttributeBomDecodingTests(ITestOutputHelper output)
{
    private const string ProbePath = "round616-probe.cs";
    private const string Driver = "round616-denied-driver";
    public static TheoryData<string, string, string> DriverFiles => DriverCases();
    public static TheoryData<string, string> SafeFiles => SafeCases();

    [Theory]
    [MemberData(nameof(DriverFiles))]
    public async Task GitAttributeBom_NativeDriverCannotBeHiddenByEncodingDetection(
        string attribute, string location, string preamble)
    {
        using var fixture = new Fixture(location, Payload(preamble, $"*.cs {attribute}={Driver}"));
        var native = await fixture.CheckAttributesAsync();
        Assert.Contains($"{ProbePath}\0{attribute}\0{Driver}\0", native.StandardOutput, StringComparison.Ordinal);
        // Reproduce the old reader independently. Git still sees the ASCII rule,
        // whereas automatic UTF-16/32 decoding hides its attribute token.
        var legacyText = string.Join("\n", File.ReadLines(fixture.ContentPath));
        var legacyContainsDriver = legacyText.Contains($"{attribute}={Driver}", StringComparison.Ordinal);
        Assert.Equal(preamble is "none" or "utf8", legacyContainsDriver);
        output.WriteLine($"Native preconditions passed: effective={native.StandardOutput.Replace('\0', '|')}; " +
            $"legacy token visible={legacyContainsDriver}; preamble={preamble}; location={location}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        fixture.AssertRejectedBeforeHead(location);
    }

    [Theory]
    [MemberData(nameof(SafeFiles))]
    public async Task GitAttributeBom_NoDriverRemainsAdmissible(string location, string preamble)
    {
        using var fixture = new Fixture(location, Payload(preamble, "*.cs text"));
        var native = await fixture.CheckAttributesAsync();
        Assert.Equal($"{ProbePath}\0filter\0unspecified\0{ProbePath}\0merge\0unspecified\0", native.StandardOutput);
        output.WriteLine($"Native safe preconditions passed: preamble={preamble}; location={location}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        fixture.AssertCompleteSafeScan();
    }

    private static byte[] Payload(string preamble, string rule)
    {
        byte[] prefix = preamble switch
        {
            "none" => [],
            "utf8" => [0xef, 0xbb, 0xbf],
            "utf16le" => [0xff, 0xfe],
            "utf16be" => [0xfe, 0xff],
            "utf32le" => [0xff, 0xfe, 0x00, 0x00],
            "utf32be" => [0x00, 0x00, 0xfe, 0xff],
            _ => throw new ArgumentException("Unknown fixture preamble.", nameof(preamble))
        };
        return [.. prefix, .. Encoding.UTF8.GetBytes("#\n" + rule + "\n")];
    }

    private static TheoryData<string, string, string> DriverCases()
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var location in new[] { "root", "nested", "info" })
        foreach (var preamble in new[] { "none", "utf8", "utf16le", "utf16be", "utf32le", "utf32be" })
            cases.Add(attribute, location, preamble);
        return cases;
    }

    private static TheoryData<string, string> SafeCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var location in new[] { "root", "nested", "info" })
        foreach (var preamble in new[] { "none", "utf8", "utf16le", "utf16be", "utf32le", "utf32be" })
            cases.Add(location, preamble);
        return cases;
    }

    private sealed class Fixture : IShellTool, IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly string _name = "round616-git-attribute-bom-" + Guid.NewGuid().ToString("N");
        private readonly string _container;
        private readonly string _commonDirectory;
        private readonly string[] _directories;
        private readonly byte[] _content;
        private readonly List<ShellCommand> _commands = [];
        public string Root { get; }
        public string ContentPath { get; }

        public Fixture(string location, byte[] content)
        {
            Assert.Contains(location, new[] { "root", "nested", "info" });
            _container = Path.GetFullPath(Path.Combine(_parent, _name));
            Assert.Equal(_name, Path.GetRelativePath(_parent, _container));
            Assert.False(Directory.Exists(_container));
            Assert.False(File.Exists(_container));
            Root = Path.Combine(_container, "worktree");
            _commonDirectory = Path.Combine(_container, "common");
            var nested = Path.Combine(Root, "nested");
            var info = Path.Combine(_commonDirectory, "info");
            _directories = location switch
            {
                "root" => [_container, Root],
                "nested" => [_container, Root, nested],
                _ => [_container, Root, _commonDirectory, info]
            };
            ContentPath = location switch
            {
                "root" => Path.Combine(Root, ".gitattributes"),
                "nested" => Path.Combine(nested, ".gitattributes"),
                _ => Path.Combine(info, "attributes")
            };
            _content = content.ToArray();
            foreach (var directory in _directories) Directory.CreateDirectory(directory);
            using var stream = new FileStream(ContentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(_content);
        }

        public async Task<CommandResult> CheckAttributesAsync()
        {
            // The override is confined to this read-only test invocation. It reads
            // the exact bytes later inspected by the public filesystem scanner.
            // No driver, Git object/index/repository/checkout or config is installed.
            string[] arguments = ["-c", $"core.attributesFile={ContentPath}", "check-attr", "-z", "filter", "merge", "--", ProbePath];
            var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
            var environment = new Dictionary<string, string?>();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                environment[key] = Environment.GetEnvironmentVariable(key);
            foreach (var pair in policy) environment[pair.Key] = pair.Value;
            var repository = RepositoryTestPaths.FindRepositoryRoot();
            var command = new ShellCommand("git", arguments, repository, Timeout: TimeSpan.FromSeconds(15),
                EnvironmentVariables: policy, ClearInheritedEnvironment: true);
            var result = await new ProcessRunner(new AgentOptions()).RunAsync(
                new ProcessInvocation("git", arguments, repository, environment, true), command, null, CancellationToken.None);
            Assert.Equal(string.Empty, result.StandardError);
            Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
            Assert.Equal(0, result.ExitCode);
            return result;
        }

        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            _commands.Add(command);
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--show-toplevel" }))
                return Task.FromResult(Success(Root));
            if (command.Arguments.SequenceEqual(new[] { "ls-tree", "-z", "--name-only", "HEAD", "--",
                    ":(top,literal).coding-agent-workspace.json" }))
                return Task.FromResult(Success(string.Empty));
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--git-common-dir" }))
                return Task.FromResult(Success(_commonDirectory));
            Assert.Equal(new[] { "grep", "-a", "-n", "-E",
                "(^|[[:space:]])[-!]?(filter|merge)(=[^[:space:]]+)?([[:space:]]|$)",
                "HEAD", "--", ":(icase).gitattributes", ":(glob,icase)**/.gitattributes" }, command.Arguments);
            // Explicit safe HEAD control, not a native HEAD-tree acceptance claim.
            return Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Failed, ExitCode = 1 });
        }

        private static CommandResult Success(string output) => new()
        {
            Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = output
        };

        public void AssertRejectedBeforeHead(string location) => Assert.Equal(
            location == "info" ? new[] { "rev-parse", "ls-tree", "rev-parse" } : new[] { "rev-parse", "ls-tree" },
            _commands.Select(c => c.Arguments[0]));

        public void AssertCompleteSafeScan() => Assert.Equal(
            new[] { "rev-parse", "ls-tree", "rev-parse", "grep" }, _commands.Select(c => c.Arguments[0]));

        public void Dispose()
        {
            Assert.Equal(_name, Path.GetRelativePath(_parent, Path.GetFullPath(_container)));
            foreach (var directory in _directories)
            {
                var relative = Path.GetRelativePath(_container, Path.GetFullPath(directory)).Replace('\\', '/');
                Assert.Contains(relative, new[] { ".", "worktree", "worktree/nested", "common", "common/info" });
                Assert.Equal((FileAttributes)0, File.GetAttributes(directory) & FileAttributes.ReparsePoint);
                var expected = _directories.Where(p => Path.GetDirectoryName(p) == directory).ToList();
                if (Path.GetDirectoryName(ContentPath) == directory) expected.Add(ContentPath);
                Assert.Equal(expected.Order(), Directory.EnumerateFileSystemEntries(directory).Order());
            }
            Assert.Equal((FileAttributes)0, File.GetAttributes(ContentPath) & FileAttributes.ReparsePoint);
            Assert.Equal(_content, File.ReadAllBytes(ContentPath));
            File.Delete(ContentPath); // Exact CreateNew-owned file, never user files or Git metadata.
            foreach (var directory in _directories.OrderByDescending(p => p.Length))
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
                Directory.Delete(directory, recursive: false); // Verified owned empty directories only.
            }
        }
    }
}
