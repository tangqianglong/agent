using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitGrepNoMatchAdmissionTests(ITestOutputHelper output)
{
    private const string Pattern = "(^|[[:space:]])[-!]?(filter|merge)(=|[[:space:]]|$)";
    private const string Driver = "round619-denied-driver";
    private const string Probe = "round619-probe.cs";
    private const string Proof = "round619-proof";
    public static TheoryData<int, string> InconsistentNoMatches => NoMatchCases();
    public static TheoryData<int, int?> OtherFailures => OtherCases();

    [Theory]
    [MemberData(nameof(InconsistentNoMatches))]
    public async Task GitGrepNoMatch_InconsistentResultCannotAuthorizeRepository(int status, string capture)
    {
        var evidence = Capture(status, capture);
        using var fixture = new Fixture(evidence);
        output.WriteLine($"Synthetic inconsistent preconditions passed: status={status}; capture={capture}; exit=1.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.NotEqual(CommandExecutionStatus.Succeeded, result.Status);
        fixture.AssertOnlySafetyCommands();
    }

    [Fact]
    public async Task GitGrepNoMatch_CompletedEmptyNoMatchRemainsAdmissible()
    {
        using var fixture = new Fixture(Capture((int)CommandExecutionStatus.Failed, "empty"));
        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        fixture.AssertOnlySafetyCommands();
    }

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task GitGrepNoMatch_OtherNonSuccessResultsRemainFailClosed(int status, int? exitCode)
    {
        using var fixture = new Fixture(new CommandResult { Status = (CommandExecutionStatus)status, ExitCode = exitCode });
        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);
        Assert.NotEqual(CommandExecutionStatus.Succeeded, result.Status);
        fixture.AssertOnlySafetyCommands();
    }

    [WindowsFact]
    public Task GitGrepNoMatch_NativeUnreadableFilterCannotAuthorizeRepository() => UnreadableAsync("filter");

    [WindowsFact]
    public Task GitGrepNoMatch_NativeUnreadableMergeCannotAuthorizeRepository() => UnreadableAsync("merge");

    private async Task UnreadableAsync(string attribute)
    {
        using var fixture = new Fixture(rule: $"*.cs {attribute}={Driver} {Proof}");
        var attributes = await fixture.CheckAttributesAsync();
        Assert.Equal($"{Probe}\0filter\0{(attribute == "filter" ? Driver : "unspecified")}\0" +
            $"{Probe}\0merge\0{(attribute == "merge" ? Driver : "unspecified")}\0{Probe}\0{Proof}\0set\0",
            attributes.StandardOutput);
        var readable = await fixture.GrepAsync(Pattern);
        Assert.Equal(CommandExecutionStatus.Succeeded, readable.Status);
        Assert.Equal(0, readable.ExitCode);
        Assert.Equal(string.Empty, readable.StandardError);
        Assert.Contains(Driver, readable.StandardOutput, StringComparison.Ordinal);

        // Windows sharing denial on our exact CreateNew-owned file only. No ACL,
        // Git metadata, directory permission or user file is modified.
        using var held = new FileStream(fixture.ContentPath, FileMode.Open, FileAccess.Read, FileShare.None);
        var unreadable = await fixture.GrepAsync(Pattern);
        Assert.Equal(CommandExecutionStatus.Failed, unreadable.Status);
        Assert.Equal(1, unreadable.ExitCode);
        Assert.Equal(string.Empty, unreadable.StandardOutput);
        Assert.Contains("blob.fixture", unreadable.StandardError, StringComparison.Ordinal);
        output.WriteLine($"Native unreadable preconditions passed: {attribute}; readable=0; locked=1; stderr nonempty; production ProcessRunner.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.NotNull(fixture.PublicGrepResult);
        Assert.Equal(1, fixture.PublicGrepResult.ExitCode);
        Assert.Contains(fixture.PublicGrepResult.StandardError, result.StandardError, StringComparison.Ordinal);
        fixture.AssertOnlySafetyCommands();
    }

    [Theory]
    [InlineData("*.cs text round619-proof", false)]
    [InlineData("*.cs filter=round619-denied-driver round619-proof", true)]
    [InlineData("*.cs merge=round619-denied-driver round619-proof", true)]
    public async Task GitGrepNoMatch_NativeReadableControlPreservesAdmission(string rule, bool risky)
    {
        using var fixture = new Fixture(rule: rule);
        var native = await fixture.GrepAsync(Pattern);
        Assert.Equal(risky ? 0 : 1, native.ExitCode);
        Assert.Equal(risky ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed, native.Status);
        Assert.Equal(string.Empty, native.StandardError);
        if (!risky) Assert.Equal(string.Empty, native.StandardOutput);
        output.WriteLine($"Native readable preconditions passed: risky={risky}; exit={native.ExitCode}; stderr empty.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(risky ? CommandExecutionStatus.Rejected : CommandExecutionStatus.Succeeded, result.Status);
        fixture.AssertOnlySafetyCommands();
    }

    private static CommandResult Capture(int status, string capture) => new()
    {
        Status = (CommandExecutionStatus)status, ExitCode = 1,
        StandardOutput = capture switch
        {
            "stdout" => "contradictory match", "stdout-whitespace" => " \r\n\t",
            "stdout-truncation" => "...[truncated]...", "stdout-null" => null!, _ => string.Empty
        },
        StandardError = capture switch
        {
            "stderr" => "could not read input", "stderr-whitespace" => " \r\n\t",
            "stderr-truncation" => "...[truncated]...", "stderr-null" => null!, _ => string.Empty
        }
    };

    private static TheoryData<int, string> NoMatchCases()
    {
        var cases = new TheoryData<int, string>();
        foreach (var status in new[] { 0, 1, 2, 3, 4, 5, 123 })
        foreach (var capture in new[] { "empty", "stdout", "stderr", "stdout-whitespace", "stderr-whitespace",
                     "stdout-truncation", "stderr-truncation", "stdout-null", "stderr-null" })
            if (status != (int)CommandExecutionStatus.Failed || capture != "empty") cases.Add(status, capture);
        return cases;
    }

    private static TheoryData<int, int?> OtherCases()
    {
        var cases = new TheoryData<int, int?>();
        foreach (var status in new[] { 1, 2, 3, 4, 5, 123 })
        foreach (var exit in new int?[] { null, -1, 0, 2, 128 }) cases.Add(status, exit);
        return cases;
    }

    private sealed class Fixture : IShellTool, IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly string _name = "round619-git-grep-no-match-" + Guid.NewGuid().ToString("N");
        private readonly byte[] _content;
        private readonly CommandResult? _synthetic;
        private readonly List<ShellCommand> _commands = [];
        public string Root { get; }
        public string ContentPath { get; }
        public CommandResult? PublicGrepResult { get; private set; }

        public Fixture(CommandResult? synthetic = null, string rule = "*.cs text round619-proof")
        {
            _synthetic = synthetic;
            Root = Path.GetFullPath(Path.Combine(_parent, _name));
            Assert.Equal(_name, Path.GetRelativePath(_parent, Root));
            Assert.False(Directory.Exists(Root));
            Assert.False(File.Exists(Root));
            ContentPath = Path.Combine(Root, "blob.fixture");
            _content = Encoding.UTF8.GetBytes(rule + "\n");
            Directory.CreateDirectory(Root);
            using var stream = new FileStream(ContentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(_content);
        }

        public async Task<CommandResult> CheckAttributesAsync()
        {
            // Process-local external file override; ASCII-only probe and values.
            var result = await ReadGitAsync(RepositoryTestPaths.FindRepositoryRoot(),
                ["-c", $"core.attributesFile={ContentPath}", "check-attr", "-z", "filter", "merge", Proof, "--", Probe]);
            Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(string.Empty, result.StandardError);
            return result;
        }

        public Task<CommandResult> GrepAsync(string pattern) => ReadGitAsync(Root,
            ["grep", "--no-index", "-a", "-n", "-E", pattern, "--", ":(literal)blob.fixture"]);

        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            _commands.Add(command);
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--show-toplevel" })) return Success(Root);
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--git-common-dir" }))
                return Success(Path.Combine(Root, "absent-common-directory"));
            if (command.Arguments.SequenceEqual(new[] { "ls-tree", "-z", "--name-only", "HEAD", "--",
                    ":(top,literal).coding-agent-workspace.json" })) return Success(string.Empty);
            Assert.Equal(new[] { "grep", "-a", "-n", "-E", Pattern, "HEAD", "--", ":(icase).gitattributes",
                ":(glob,icase)**/.gitattributes" }, command.Arguments);
            // Adapt only the source to identical owned bytes. This proves native
            // result admission, not HEAD-tree selection or missing-object recovery.
            PublicGrepResult = _synthetic ?? await GrepAsync(command.Arguments[4]);
            return PublicGrepResult;
        }

        private static Task<CommandResult> ReadGitAsync(string directory, IReadOnlyList<string> arguments)
        {
            var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
            var environment = new Dictionary<string, string?>();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                environment[key] = Environment.GetEnvironmentVariable(key);
            foreach (var pair in policy) environment[pair.Key] = pair.Value;
            var command = new ShellCommand("git", arguments, directory, Timeout: TimeSpan.FromSeconds(15),
                EnvironmentVariables: policy, ClearInheritedEnvironment: true);
            // Use the actual production status, exit code and bounded output capture.
            return new ProcessRunner(new AgentOptions { MaxCommandOutputLength = 8192 }).RunAsync(
                new ProcessInvocation("git", arguments, directory, environment, true), command, null, CancellationToken.None);
        }

        private static CommandResult Success(string value) => new()
        {
            Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = value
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
            File.Delete(ContentPath); // Exact owned file only; no Git metadata or user files.
            Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
            Directory.Delete(Root, recursive: false); // Verified owned empty directory only.
        }
    }
}
