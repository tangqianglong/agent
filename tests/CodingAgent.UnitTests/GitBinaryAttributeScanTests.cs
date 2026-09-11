using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitBinaryAttributeScanTests
{
    private const string ProbePath = "round614-probe.cs";
    private const string Driver = "round614-denied-driver";
    private const string Pattern = "(^|[[:space:]])[-!]?(filter|merge)(=[^[:space:]]+)?([[:space:]]|$)";
    public static TheoryData<string, string, string> BinaryDrivers => DriverCases(binary: true);
    public static TheoryData<string, string, string> PlainDrivers => DriverCases(binary: false);
    public static TheoryData<string, string> SafeBinaryFiles => SafeCases();

    [Theory]
    [MemberData(nameof(BinaryDrivers))]
    public async Task GitBinaryAttribute_NativeNulBearingDriverCannotPassPublicSafetyScan(
        string attribute, string layout, string newline)
    {
        using var fixture = new Fixture(BuildPayload($"*.cs {attribute}={Driver}", layout, newline));
        var attributes = await fixture.CheckAttributesAsync();
        Assert.Contains($"{ProbePath}\0{attribute}\0{Driver}\0", attributes.StandardOutput, StringComparison.Ordinal);
        var ignored = await fixture.GrepAsync("-I", Pattern);
        Assert.Equal(CommandExecutionStatus.Failed, ignored.Status);
        Assert.Equal(1, ignored.ExitCode);
        Assert.Equal(string.Empty, ignored.StandardOutput);
        var text = await fixture.GrepAsync("-a", Pattern);
        Assert.True(text.IsSuccess, text.StandardError);
        Assert.Equal(0, text.ExitCode);
        Assert.Contains(Driver, text.StandardOutput, StringComparison.Ordinal);

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal(0, fixture.PublicGrepResult!.ExitCode);
        fixture.AssertOnlySafetyCommands();
    }

    [Theory]
    [MemberData(nameof(PlainDrivers))]
    public async Task GitBinaryAttribute_PlainDriverRemainsRejected(
        string attribute, string layout, string newline)
    {
        using var fixture = new Fixture(BuildPayload($"*.cs {attribute}={Driver}", layout, newline));
        var attributes = await fixture.CheckAttributesAsync();
        Assert.Contains($"{ProbePath}\0{attribute}\0{Driver}\0", attributes.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(0, (await fixture.GrepAsync("-I", Pattern)).ExitCode);
        Assert.Equal(0, (await fixture.GrepAsync("-a", Pattern)).ExitCode);

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal(0, fixture.PublicGrepResult!.ExitCode);
        fixture.AssertOnlySafetyCommands();
    }

    [Theory]
    [MemberData(nameof(SafeBinaryFiles))]
    public async Task GitBinaryAttribute_NulWithoutDriverRemainsAdmissible(string layout, string newline)
    {
        using var fixture = new Fixture(BuildPayload("*.cs text", layout, newline));
        var attributes = await fixture.CheckAttributesAsync();
        Assert.Equal($"{ProbePath}\0filter\0unspecified\0{ProbePath}\0merge\0unspecified\0", attributes.StandardOutput);
        Assert.Equal(1, (await fixture.GrepAsync("-I", Pattern)).ExitCode);
        Assert.Equal(1, (await fixture.GrepAsync("-a", Pattern)).ExitCode);

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(1, fixture.PublicGrepResult!.ExitCode);
        fixture.AssertOnlySafetyCommands();
    }

    private static string BuildPayload(string rule, string layout, string newline) => layout switch
    {
        "prefix" => "# binary\0marker" + newline + rule + newline,
        "suffix" => rule + newline + "# binary\0marker" + newline,
        "inline" => rule + "\0 ignored" + newline,
        "plain" => rule + newline,
        _ => throw new ArgumentException("Unknown fixture layout.", nameof(layout))
    };

    private static TheoryData<string, string, string> DriverCases(bool binary)
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var layout in binary ? new[] { "prefix", "suffix", "inline" } : new[] { "plain" })
        foreach (var newline in new[] { "\n", "\r\n" }) cases.Add(attribute, layout, newline);
        return cases;
    }

    private static TheoryData<string, string> SafeCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var layout in new[] { "prefix", "suffix", "inline" })
        foreach (var newline in new[] { "\n", "\r\n" }) cases.Add(layout, newline);
        return cases;
    }

    private sealed class Fixture : IShellTool, IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly string _name = $"git-binary-attributes-{Guid.NewGuid():N}";
        private readonly byte[] _content;
        private readonly List<ShellCommand> _commands = [];
        public string Root { get; }
        private string ContentPath => Path.Combine(Root, "blob.fixture");
        public CommandResult? PublicGrepResult { get; private set; }

        public Fixture(string content)
        {
            _content = Encoding.UTF8.GetBytes(content);
            Root = Path.GetFullPath(Path.Combine(_parent, _name));
            Assert.Equal(_name, Path.GetRelativePath(_parent, Root));
            Assert.False(Directory.Exists(Root));
            Assert.False(File.Exists(Root));
            Directory.CreateDirectory(Root);
            using var stream = new FileStream(ContentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(_content);
        }

        public async Task<CommandResult> CheckAttributesAsync()
        {
            var result = await ReadGitAsync(RepositoryTestPaths.FindRepositoryRoot(),
                ["-c", $"core.attributesFile={ContentPath}", "check-attr", "-z", "filter", "merge", "--", ProbePath]);
            Assert.True(result.IsSuccess, result.StandardError);
            Assert.Equal(0, result.ExitCode);
            return result;
        }

        public Task<CommandResult> GrepAsync(string binaryFlag, string pattern) => ReadGitAsync(Root,
            ["grep", "--no-index", binaryFlag, "-n", "-E", pattern, "--", ":(literal)blob.fixture"]);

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
            Assert.Equal("grep", command.Arguments[0]);
            Assert.Contains(command.Arguments[1], new[] { "-I", "-a" });
            Assert.Equal(new[] { "-n", "-E", Pattern, "HEAD", "--", ":(icase).gitattributes", ":(glob,icase)**/.gitattributes" },
                command.Arguments.Skip(2));
            // The only adapter substitution is the input source: the same bytes are
            // read through --no-index rather than installing a HEAD blob/repository.
            // Preserve the actual production binary flag, regex and line options.
            PublicGrepResult = await GrepAsync(command.Arguments[1], command.Arguments[4]);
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
            Assert.Equal(_name, Path.GetRelativePath(_parent, Path.GetFullPath(Root)));
            Assert.Equal((FileAttributes)0, File.GetAttributes(Root) & FileAttributes.ReparsePoint);
            Assert.Equal(new[] { ContentPath }, Directory.EnumerateFileSystemEntries(Root));
            Assert.Equal((FileAttributes)0, File.GetAttributes(ContentPath) & FileAttributes.ReparsePoint);
            Assert.Equal(_content, File.ReadAllBytes(ContentPath));
            File.Delete(ContentPath); // Exact CreateNew-owned file; no user files or Git metadata.
            Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
            Directory.Delete(Root, recursive: false); // Verified owned empty directory only.
        }
    }
}
