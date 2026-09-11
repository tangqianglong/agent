using System.Globalization;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitAttributeCommentWhitespaceTests(ITestOutputHelper output)
{
    private const string Driver = "round617-denied-driver";
    private const string ProofAttribute = "round617-proof";
    private const string PlainProbe = "round617-probe.cs";
    // Git attr.c's blank set is SP, HT, CR and LF. VT/FF and UTF-8-encoded
    // Unicode whitespace are pattern bytes, not indentation before a comment.
    private static readonly string[] GitBlank = ["0020", "0009", "000D", "000A"];
    private static readonly string[] NonGitWhitespace =
    [
        "000B", "000C", "0085", "00A0", "1680", "2000", "2001", "2002", "2003", "2004", "2005",
        "2006", "2007", "2008", "2009", "200A", "2028", "2029", "202F", "205F", "3000"
    ];
    private static readonly string[] Locations = ["root", "nested", "info"];

    public static TheoryData<string, string, string> HiddenDrivers => DriverCases(NonGitWhitespace);
    public static TheoryData<string, string, string> IndentedDrivers => DriverCases(GitBlank);
    public static TheoryData<string, string> SafeRules => SafeRuleCases();
    public static TheoryData<string, string, bool> Comments => CommentCases();

    [Theory]
    [MemberData(nameof(HiddenDrivers))]
    public async Task GitAttributeWhitespace_NativeDriverMustNotBeMistakenForComment(
        string attribute, string location, string codePoint)
    {
        var prefix = Character(codePoint);
        var probe = prefix + "#" + PlainProbe;
        var rule = prefix + $"#*.cs {attribute}={Driver} {ProofAttribute}";
        using var fixture = new Fixture(location, Payload(rule), probe);
        var native = await fixture.CheckAttributesAsync();
        Assert.Equal(Attributes(probe, attribute == "filter" ? Driver : "unspecified",
            attribute == "merge" ? Driver : "unspecified", "set"), native.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal));
        // Independently reproduce the prior filesystem comment decision, using
        // the BOM-safe reader. All native effective-attribute checks precede it.
        using (var reader = new StreamReader(fixture.ContentPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: false))
        {
            var line = reader.ReadLine();
            Assert.NotNull(line);
            Assert.True(line.TrimStart().StartsWith('#'));
        }
        output.WriteLine($"Native driver preconditions passed: {attribute}; U+{codePoint}; {location}; legacy comment=true.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        fixture.AssertRejectedBeforeHead(location);
    }

    [Theory]
    [MemberData(nameof(IndentedDrivers))]
    public async Task GitAttributeWhitespace_GitBlankIndentedDriverRemainsRejected(
        string attribute, string location, string codePoint)
    {
        using var fixture = new Fixture(location, Payload(Character(codePoint) + $"*.cs {attribute}={Driver} {ProofAttribute}"), PlainProbe);
        var native = await fixture.CheckAttributesAsync();
        Assert.Equal(Attributes(PlainProbe, attribute == "filter" ? Driver : "unspecified",
            attribute == "merge" ? Driver : "unspecified", "set"), native.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal));
        output.WriteLine($"Native driver control preconditions passed: {attribute}; U+{codePoint}; {location}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        fixture.AssertRejectedBeforeHead(location);
    }

    [Theory]
    [MemberData(nameof(Comments))]
    public async Task GitAttributeWhitespace_TrueCommentRemainsAdmissible(
        string location, string codePoint, bool utf8Bom)
    {
        var prefix = codePoint == "none" ? string.Empty : Character(codePoint);
        using var fixture = new Fixture(location, Payload(prefix + $"#*.cs filter={Driver} merge={Driver} {ProofAttribute}", utf8Bom), PlainProbe);
        var native = await fixture.CheckAttributesAsync();
        Assert.Equal(Attributes(PlainProbe, "unspecified", "unspecified", "unspecified"), native.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal));
        output.WriteLine($"Native comment preconditions passed: {codePoint}; {location}; UTF8BOM={utf8Bom}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        fixture.AssertCompleteSafeScan();
    }

    [Theory]
    [MemberData(nameof(SafeRules))]
    public async Task GitAttributeWhitespace_NonCommentTextRuleRemainsAdmissible(string location, string codePoint)
    {
        var prefix = Character(codePoint);
        var probe = prefix + "#" + PlainProbe;
        using var fixture = new Fixture(location, Payload(prefix + $"#*.cs text {ProofAttribute}"), probe);
        var native = await fixture.CheckAttributesAsync();
        Assert.Equal(Attributes(probe, "unspecified", "unspecified", "set"), native.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal));
        output.WriteLine($"Native text rule preconditions passed: U+{codePoint}; {location}; proof=set.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        fixture.AssertCompleteSafeScan();
    }

    private static string Character(string codePoint) =>
        char.ConvertFromUtf32(int.Parse(codePoint, NumberStyles.HexNumber, CultureInfo.InvariantCulture));

    private static byte[] Payload(string rule, bool utf8Bom = false) =>
        [.. utf8Bom ? new byte[] { 0xef, 0xbb, 0xbf } : [], .. Encoding.UTF8.GetBytes(rule + "\n")];

    // Native output is C-quoted ASCII so Windows console decoding cannot
    // corrupt UTF-8 path bytes. Only the controlled fixture paths are supported.
    private static string Attributes(string path, string filter, string merge, string proof)
    {
        var encoded = path;
        if (path != PlainProbe)
        {
            var quoted = new StringBuilder("\"");
            foreach (var value in Encoding.UTF8.GetBytes(path))
            {
                if (value == 0x0b) quoted.Append("\\v");
                else if (value == 0x0c) quoted.Append("\\f");
                else if (value >= 0x80) quoted.Append('\\').Append(Convert.ToString(value, 8).PadLeft(3, '0'));
                else quoted.Append((char)value);
            }
            encoded = quoted.Append('"').ToString();
        }
        return $"{encoded}: filter: {filter}\n{encoded}: merge: {merge}\n{encoded}: {ProofAttribute}: {proof}\n";
    }

    private static TheoryData<string, string, string> DriverCases(IEnumerable<string> codePoints)
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var location in Locations)
        foreach (var codePoint in codePoints)
            cases.Add(attribute, location, codePoint);
        return cases;
    }

    private static TheoryData<string, string> SafeRuleCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var location in Locations)
        foreach (var codePoint in NonGitWhitespace)
            cases.Add(location, codePoint);
        return cases;
    }

    private static TheoryData<string, string, bool> CommentCases()
    {
        var cases = new TheoryData<string, string, bool>();
        foreach (var location in Locations)
        foreach (var codePoint in GitBlank.Prepend("none"))
        foreach (var utf8Bom in new[] { false, true })
            cases.Add(location, codePoint, utf8Bom);
        return cases;
    }

    private sealed class Fixture : IShellTool, IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly string _name = "round617-git-attribute-whitespace-" + Guid.NewGuid().ToString("N");
        private readonly string _container;
        private readonly string _commonDirectory;
        private readonly string[] _directories;
        private readonly byte[] _content;
        private readonly string _probePath;
        private readonly List<ShellCommand> _commands = [];
        public string Root { get; }
        public string ContentPath { get; }

        public Fixture(string location, byte[] content, string probePath)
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
            _probePath = probePath;
            foreach (var directory in _directories) Directory.CreateDirectory(directory);
            using var stream = new FileStream(ContentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(_content);
        }

        public async Task<CommandResult> CheckAttributesAsync()
        {
            // The override is confined to this read-only test invocation. It reads
            // the exact bytes later inspected by the public filesystem scanner.
            // Quoted output is ASCII; a unique proof attribute avoids repository
            // text=auto overriding the external-file pattern-matching control.
            // No driver, Git object/index/repository/checkout or config is installed.
            string[] arguments = ["-c", $"core.attributesFile={ContentPath}", "-c", "core.quotePath=true", "check-attr", "filter", "merge", ProofAttribute, "--", _probePath];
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
