using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitAttributeValueAdmissionTests(ITestOutputHelper output)
{
    private const string Probe = "round618-probe.cs";
    private const string Proof = "round618-proof";
    private const string LegacyGrepPattern = "(^|[[:space:]])[-!]?(filter|merge)(=[^[:space:]]+)?([[:space:]]|$)";
    private static readonly Regex LegacyFilePattern = new(@"(^|\s)[-!]?(filter|merge)(=[^\s]+)?(\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] Locations = ["root", "nested", "info", "head-adapter"];
    private static readonly string[] Values =
    [
        "empty", "plain", "000B", "000C", "0085", "00A0", "1680", "2000", "2001", "2002", "2003",
        "2004", "2005", "2006", "2007", "2008", "2009", "200A", "2028", "2029", "202F", "205F", "3000"
    ];
    public static TheoryData<string, string, string> DriverValues => DriverCases();
    public static TheoryData<string, string> SafeNames => SafeCases();
    public static TheoryData<string, string, string> ConservativeStates => StateCases();

    [Theory]
    [MemberData(nameof(DriverValues))]
    public async Task GitAttributeValue_AssignmentCannotEvadeEitherScanner(string attribute, string location, string valueKind)
    {
        var value = Value(valueKind);
        var rule = $"*.cs {attribute}={value} {Proof}";
        using var fixture = new Fixture(location, rule);
        var native = await fixture.CheckAttributesAsync();
        Assert.Equal(Attributes(attribute == "filter" ? value : "unspecified",
            attribute == "merge" ? value : "unspecified"), native.StandardOutput);
        var legacyGrep = await fixture.GrepAsync(LegacyGrepPattern);
        output.WriteLine($"Native driver preconditions passed: {attribute}; {location}; value={valueKind}; " +
            $"legacyFileMatch={LegacyFilePattern.IsMatch(rule)}; legacyGrepExit={legacyGrep.ExitCode}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        fixture.AssertRejected(location);
    }

    [Theory]
    [MemberData(nameof(SafeNames))]
    public async Task GitAttributeValue_UnrelatedAttributeRemainsAdmissible(string location, string attribute)
    {
        var rule = $"*.cs {attribute}=round618-value {Proof}";
        using var fixture = new Fixture(location, rule);
        var native = await fixture.CheckAttributesAsync();
        Assert.Equal(Attributes("unspecified", "unspecified"), native.StandardOutput);
        Assert.DoesNotMatch(LegacyFilePattern, rule);
        Assert.Equal(1, (await fixture.GrepAsync(LegacyGrepPattern)).ExitCode);
        output.WriteLine($"Native safe preconditions passed: {attribute}; {location}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        fixture.AssertCompleteScan();
    }

    [Theory]
    [MemberData(nameof(ConservativeStates))]
    public async Task GitAttributeValue_ExistingConservativeStateRejectionIsPreserved(string attribute, string location, string state)
    {
        var token = state switch { "set" => attribute, "unset" => "-" + attribute, _ => "!" + attribute };
        var value = state == "reset" ? "unspecified" : state;
        var rule = $"*.cs {token} {Proof}";
        using var fixture = new Fixture(location, rule);
        var native = await fixture.CheckAttributesAsync();
        Assert.Equal(Attributes(attribute == "filter" ? value : "unspecified",
            attribute == "merge" ? value : "unspecified"), native.StandardOutput);
        Assert.Matches(LegacyFilePattern, rule);
        Assert.Equal(0, (await fixture.GrepAsync(LegacyGrepPattern)).ExitCode);
        output.WriteLine($"Native conservative state preconditions passed: {attribute}; {location}; state={state}.");

        var result = await new GitTool(fixture).ValidateRepositorySafetyAsync(fixture.Root, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        fixture.AssertRejected(location);
    }

    private static string Value(string kind) => kind switch
    {
        "empty" => string.Empty,
        "plain" => "round618-driver",
        _ => char.ConvertFromUtf32(int.Parse(kind, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
    };

    private static string Attributes(string filter, string merge) =>
        $"{Probe}\0filter\0{filter}\0{Probe}\0merge\0{merge}\0{Probe}\0{Proof}\0set\0";

    private static TheoryData<string, string, string> DriverCases()
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var location in Locations)
        foreach (var value in Values) cases.Add(attribute, location, value);
        return cases;
    }

    private static TheoryData<string, string> SafeCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (var location in Locations)
        foreach (var attribute in new[] { "text", "filtering", "filter-extra", "myfilter", "mergeable" })
            cases.Add(location, attribute);
        return cases;
    }

    private static TheoryData<string, string, string> StateCases()
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var attribute in new[] { "filter", "merge" })
        foreach (var location in Locations)
        foreach (var state in new[] { "set", "unset", "reset" }) cases.Add(attribute, location, state);
        return cases;
    }

    private sealed class Fixture : IShellTool, IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly string _name = "round618-git-attribute-value-" + Guid.NewGuid().ToString("N");
        private readonly string _container;
        private readonly string _commonDirectory;
        private readonly string _contentPath;
        private readonly string[] _directories;
        private readonly byte[] _content;
        private readonly bool _headAdapter;
        private readonly List<ShellCommand> _commands = [];
        public string Root { get; }
        public CommandResult? PublicGrepResult { get; private set; }

        public Fixture(string location, string rule)
        {
            Assert.Contains(location, Locations);
            _container = Path.GetFullPath(Path.Combine(_parent, _name));
            Assert.Equal(_name, Path.GetRelativePath(_parent, _container));
            Assert.False(Directory.Exists(_container));
            Assert.False(File.Exists(_container));
            Root = Path.Combine(_container, "worktree");
            _commonDirectory = Path.Combine(_container, "common");
            var nested = Path.Combine(Root, "nested");
            var info = Path.Combine(_commonDirectory, "info");
            _headAdapter = location == "head-adapter";
            _directories = location switch
            {
                "nested" => [_container, Root, nested],
                "info" => [_container, Root, _commonDirectory, info],
                _ => [_container, Root]
            };
            _contentPath = location switch
            {
                "root" => Path.Combine(Root, ".gitattributes"),
                "nested" => Path.Combine(nested, ".gitattributes"),
                "info" => Path.Combine(info, "attributes"),
                _ => Path.Combine(_container, "blob.fixture")
            };
            _content = Encoding.UTF8.GetBytes(rule + "\n");
            foreach (var directory in _directories) Directory.CreateDirectory(directory);
            using var stream = new FileStream(_contentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(_content);
        }

        public async Task<CommandResult> CheckAttributesAsync()
        {
            // Read the exact bytes through a test-only external-file override.
            // No driver/config file, repository, index, object or checkout is installed.
            var result = await ReadGitAsync(RepositoryTestPaths.FindRepositoryRoot(),
                ["-c", $"core.attributesFile={_contentPath}", "check-attr", "-z", "filter", "merge", Proof, "--", Probe]);
            Assert.Equal(0, result.ExitCode);
            return result;
        }

        public Task<CommandResult> GrepAsync(string pattern) => ReadGitAsync(_container,
            ["grep", "--no-index", "-a", "-n", "-E", pattern, "--",
                ":(literal)" + Path.GetRelativePath(_container, _contentPath).Replace('\\', '/')]);

        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            _commands.Add(command);
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--show-toplevel" })) return Success(Root);
            if (command.Arguments.SequenceEqual(new[] { "rev-parse", "--git-common-dir" })) return Success(_commonDirectory);
            if (command.Arguments.SequenceEqual(new[] { "ls-tree", "-z", "--name-only", "HEAD", "--",
                    ":(top,literal).coding-agent-workspace.json" })) return Success(string.Empty);
            Assert.Equal(9, command.Arguments.Count);
            Assert.Equal(new[] { "grep", "-a", "-n", "-E" }, command.Arguments.Take(4));
            Assert.NotEmpty(command.Arguments[4]);
            Assert.Equal(new[] { "HEAD", "--", ":(icase).gitattributes", ":(glob,icase)**/.gitattributes" }, command.Arguments.Skip(5));
            if (!_headAdapter)
                return new CommandResult { Status = CommandExecutionStatus.Failed, ExitCode = 1 }; // Explicit safe HEAD control.
            // Execute the actual production expression against identical bytes.
            // Only the input source is adapted; this does not prove native HEAD-tree selection.
            PublicGrepResult = await GrepAsync(command.Arguments[4]);
            return PublicGrepResult;
        }

        private static async Task<CommandResult> ReadGitAsync(string directory, IReadOnlyList<string> arguments)
        {
            // Strict UTF-8 is test-only: native attribute values are unquoted bytes,
            // so implicit Windows console decoding would corrupt this evidence.
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false, true),
                StandardErrorEncoding = new UTF8Encoding(false, true)
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
            foreach (var pair in GitCommandEnvironmentPolicy.CreateEnvironment())
                if (pair.Value is not null) start.Environment[pair.Key] = pair.Value;
            using var process = new Process { StartInfo = start };
            Assert.True(process.Start());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stdout = ReadBoundedAsync(process.StandardOutput, deadline.Token);
            var stderr = ReadBoundedAsync(process.StandardError, deadline.Token);
            try
            {
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token));
            }
            catch
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                throw; // Fixture failures are never converted into admission evidence.
            }
            Assert.Equal(string.Empty, await stderr);
            Assert.Contains(process.ExitCode, new[] { 0, 1 });
            return new CommandResult
            {
                Status = process.ExitCode == 0 ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed,
                ExitCode = process.ExitCode, StandardOutput = await stdout, StandardError = await stderr
            };
        }

        private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
        {
            var result = new StringBuilder();
            var buffer = new char[256];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
            {
                if (result.Length + count > 8192) throw new InvalidDataException("Native fixture output exceeded its bound.");
                result.Append(buffer, 0, count);
            }
            return result.ToString();
        }

        private static CommandResult Success(string output) => new()
        {
            Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = output
        };

        public void AssertRejected(string location)
        {
            if (location == "head-adapter")
            {
                AssertCompleteScan();
                Assert.NotNull(PublicGrepResult);
                Assert.Equal(0, PublicGrepResult.ExitCode);
            }
            else Assert.Equal(location == "info" ? new[] { "rev-parse", "ls-tree", "rev-parse" } : new[] { "rev-parse", "ls-tree" },
                _commands.Select(c => c.Arguments[0]));
        }

        public void AssertCompleteScan() => Assert.Equal(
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
                if (Path.GetDirectoryName(_contentPath) == directory) expected.Add(_contentPath);
                Assert.Equal(expected.Order(), Directory.EnumerateFileSystemEntries(directory).Order());
            }
            Assert.Equal((FileAttributes)0, File.GetAttributes(_contentPath) & FileAttributes.ReparsePoint);
            Assert.Equal(_content, File.ReadAllBytes(_contentPath));
            File.Delete(_contentPath); // Exact CreateNew-owned file; never Git metadata or user files.
            foreach (var directory in _directories.OrderByDescending(p => p.Length))
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
                Directory.Delete(directory, recursive: false); // Verified owned empty directories only.
            }
        }
    }
}
