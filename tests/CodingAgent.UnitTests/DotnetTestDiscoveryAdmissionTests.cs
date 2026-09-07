using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DotnetTestDiscoveryAdmissionTests(ITestOutputHelper output) : IDisposable
{
    private const string Project = "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>";
    private const string Canary = "OwnedSynthetic467Canary";
    private readonly string _base = CreateBase();
    private readonly List<string> _links = [];
    private string Root => Path.Combine(_base, "workspace");

    public static IEnumerable<object[]> RejectedInputs()
    {
        foreach (var mode in new[] { "malformed", "dtd-empty", "dtd-entity", "invalid-utf8", "oversize", "tree-budget", "locked-file" })
            foreach (var durable in new[] { false, true })
                foreach (var withGoodProject in new[] { false, true })
                    yield return [mode, durable, withGoodProject];
    }

    [Theory]
    [MemberData(nameof(RejectedInputs))]
    public async Task IncompleteDiscoveryCannotDispatchPartialTestsOrFallback(string mode, bool durable, bool withGoodProject)
    {
        var options = new AgentOptions();
        if (withGoodProject) Write("Good.csproj", Project);
        var content = mode switch
        {
            "malformed" => $"<Project><{Canary}></Project>",
            "dtd-empty" => "<!DOCTYPE Project []>" + Project,
            "dtd-entity" => "<!DOCTYPE Project [<!ENTITY flag 'true'>]><Project><IsTestProject>&flag;</IsTestProject></Project>",
            "oversize" => Project + "<!--" + new string('x', 2048) + "-->",
            _ => Project
        };
        var path = Write("Source.csproj", content);
        if (mode == "invalid-utf8") File.WriteAllBytes(path, [0xff, 0xff, 0x3c, 0x3e]);
        if (mode == "oversize") options.MaxIndexFileBytes = 512;
        if (mode == "tree-budget") { options.MaxProjectTreeEntries = 1; Write("noise.txt", "not a project"); }
        var bytes = File.ReadAllBytes(path);
        var fixture = new DispatchFixture(options, durable);
        Exception? error;
        using (var locked = mode == "locked-file" ? File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            error = await Record.ExceptionAsync(async () => { await fixture.RunAsync(Root, CancellationToken.None); });
        output.WriteLine($"DISCOVERY467_REJECTION mode={mode} durable={durable} good={withGoodProject} shell={fixture.Shell.Commands.Count} durableRequests={fixture.Durable.Requests.Count} error={error?.GetType().Name ?? "none"}");
        Assert.Equal(bytes, File.ReadAllBytes(path));
        AssertSanitized(Assert.IsType<IOException>(error));
        AssertNoDispatch(fixture);
    }

    [Theory]
    [InlineData("outside-directory", false)]
    [InlineData("outside-directory", true)]
    [InlineData("nonproject-directory", false)]
    [InlineData("nonproject-directory", true)]
    [InlineData("root-junction", false)]
    [InlineData("root-junction", true)]
    public async Task LinkedTreeCannotExtendTestDiscoveryAuthority(string mode, bool durable)
    {
        Write("Good.csproj", Project);
        var outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(outside);
        var outsideFile = Path.Combine(outside, mode == "nonproject-directory" ? "note.txt" : "Remote.csproj");
        File.WriteAllText(outsideFile, Project);
        var before = File.ReadAllBytes(outsideFile);
        var link = mode == "root-junction" ? Path.Combine(_base, "alias") : Path.Combine(Root, "linked");
        _links.Add(link);
        Assert.True(FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(link, mode == "root-junction" ? Root : outside),
            "Owned directory-link fixture must be created; this coverage must not silently pass without a link.");
        var fixture = new DispatchFixture(new AgentOptions(), durable);
        var error = await Record.ExceptionAsync(async () => { await fixture.RunAsync(mode == "root-junction" ? link : Root, CancellationToken.None); });
        output.WriteLine($"DISCOVERY467_LINK mode={mode} durable={durable} shell={fixture.Shell.Commands.Count} durableRequests={fixture.Durable.Requests.Count} error={error?.GetType().Name ?? "none"}");
        Assert.Equal(before, File.ReadAllBytes(outsideFile));
        AssertSanitized(Assert.IsType<UnauthorizedAccessException>(error));
        AssertNoDispatch(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreCanceledDiscoveryCannotExecuteFallback(bool durable)
    {
        var fixture = new DispatchFixture(new AgentOptions(), durable);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunAsync(Root, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertNoDispatch(fixture);
    }

    [Theory]
    [InlineData("bytes", false)]
    [InlineData("bytes", true)]
    [InlineData("entries", false)]
    [InlineData("entries", true)]
    public async Task DiscoveryLimitsAreCapturedAtConstruction(string mode, bool durable)
    {
        var options = new AgentOptions { MaxIndexFileBytes = 512, MaxProjectTreeEntries = 1 };
        Write("Source.csproj", mode == "bytes" ? Project + "<!--" + new string('x', 1024) + "-->" : Project);
        if (mode == "entries") Write("noise.txt", "not a project");
        var fixture = new DispatchFixture(options, durable);
        options.MaxIndexFileBytes = 100_000;
        options.MaxProjectTreeEntries = 100_000;
        var error = await Assert.ThrowsAsync<IOException>(() => fixture.RunAsync(Root, CancellationToken.None));
        AssertSanitized(error);
        AssertNoDispatch(fixture);
    }

    [Theory]
    [InlineData("bytes", false)]
    [InlineData("bytes", true)]
    [InlineData("entries", false)]
    [InlineData("entries", true)]
    public async Task ExactConfiguredBoundaryRemainsAdmitted(string mode, bool durable)
    {
        var content = Project + "<!--é🙂-->";
        Write("Source.csproj", content);
        var options = new AgentOptions { MaxIndexFileBytes = mode == "bytes" ? Encoding.UTF8.GetByteCount(content) : 100_000, MaxProjectTreeEntries = 1 };
        var fixture = new DispatchFixture(options, durable);
        var result = await fixture.RunAsync(Root, CancellationToken.None);
        Assert.True(result.IsSuccess);
        Assert.Single(fixture.Commands);
        AssertCompatibility(fixture, "exact-" + mode, durable);
    }

    public static IEnumerable<object[]> AdmittedInputs()
    {
        foreach (var mode in new[] { "flag", "sdk-include", "sdk-update", "namespace", "xml-literals", "sorted", "ignored-output", "no-tests", "utf8-bom", "utf16-le", "utf16-be", "utf32-le", "utf16-le-no-bom", "utf16-be-no-bom", "utf32-be", "latin1-declaration" })
            foreach (var durable in new[] { false, true })
                yield return [mode, durable];
    }

    [Theory]
    [MemberData(nameof(AdmittedInputs))]
    public async Task AdmittedDiscoveryPreservesCommandsCountsAndDurableIdentity(string mode, bool durable)
    {
        var content = mode switch
        {
            "sdk-include" => "<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.0\" /></ItemGroup></Project>",
            "sdk-update" => "<Project><ItemGroup><PackageReference Update=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>",
            "namespace" => "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><PropertyGroup><IsTestProject> TRUE </IsTestProject></PropertyGroup></Project>",
            "xml-literals" => "<Project><!-- <!DOCTYPE fake> --><IsTestProject>tr&#117;e</IsTestProject><Note>A&amp;B&lt;C</Note></Project>",
            "no-tests" => "<Project><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>",
            _ => Project
        };
        if (mode is "utf16-le-no-bom" or "utf16-be-no-bom")
            content = "<?xml version=\"1.0\" encoding=\"utf-16\"?>" + content;
        if (mode == "latin1-declaration")
            content = "<?xml version=\"1.0\" encoding=\"iso-8859-1\"?><Project><IsTestProject>true</IsTestProject><Note>café</Note></Project>";
        var encoding = mode switch
        {
            "utf8-bom" => (Encoding)new UTF8Encoding(true, true),
            "utf16-le" => new UnicodeEncoding(false, true, true),
            "utf16-be" => new UnicodeEncoding(true, true, true),
            "utf32-le" => new UTF32Encoding(false, true, true),
            "utf32-be" => new UTF32Encoding(true, true, true),
            "utf16-le-no-bom" => new UnicodeEncoding(false, false, true),
            "utf16-be-no-bom" => new UnicodeEncoding(true, false, true),
            "latin1-declaration" => Encoding.Latin1,
            _ => new UTF8Encoding(false, true)
        };
        var path = Write("Zeta.csproj", content, encoding);
        var before = File.ReadAllBytes(path);
        if (mode == "sorted") Write("Checks/Alpha.csproj", Project);
        if (mode == "ignored-output") { Write("bin/Bad.csproj", "<broken>"); Write("obj/Nested/Bad.csproj", "<broken>"); }
        var fixture = new DispatchFixture(new AgentOptions(), durable);
        var result = await fixture.RunAsync(Root, CancellationToken.None);
        var count = mode == "sorted" ? 2 : 1;
        Assert.True(result.IsSuccess);
        Assert.Equal(count, result.TotalTests);
        Assert.Equal(count, fixture.Commands.Count);
        Assert.Equal(before, File.ReadAllBytes(path));
        if (mode == "no-tests") Assert.Equal(["test", "--nologo"], Assert.Single(fixture.Commands).Arguments);
        else
        {
            var expected = mode == "sorted" ? new[] { Path.Combine("Checks", "Alpha.csproj"), "Zeta.csproj" } : new[] { "Zeta.csproj" };
            Assert.Equal(expected, fixture.Commands.Select(command => command.Arguments[1]));
        }
        AssertCompatibility(fixture, mode, durable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitConfiguredCommandSelectionRemainsSeparateFromAutomaticDiscovery(bool durable)
    {
        Write("codingagent.json", "{\"test\":[\"test\",\"--nologo\"]}");
        Write("Bad.csproj", "<broken>");
        var fixture = new DispatchFixture(new AgentOptions(), durable);
        Assert.True((await fixture.RunAsync(Root, CancellationToken.None)).IsSuccess);
        Assert.Equal(["test", "--nologo"], Assert.Single(fixture.Commands).Arguments);
        AssertCompatibility(fixture, "explicit-config", durable);
    }

    private void AssertCompatibility(DispatchFixture fixture, string mode, bool durable)
    {
        Assert.All(fixture.Commands, command => Assert.Equal(Root, command.WorkingDirectory));
        if (durable)
        {
            Assert.Empty(fixture.Shell.Commands);
            Assert.Equal(fixture.Durable.Requests.Count, fixture.Fingerprint.Calls);
            Assert.All(fixture.Durable.Requests, request =>
            {
                Assert.Equal(DurableReplayClass.Never, request.ReplayClass);
                Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
                Assert.Equal(DispatchFixture.Operation.NodeKey, request.Context.NodeKey);
                Assert.Equal(DispatchFixture.Operation.WorkspaceId, request.Context.WorkspaceId);
                Assert.Equal(DispatchFixture.Operation.WorkspaceGeneration, request.Context.WorkspaceGeneration);
                Assert.Equal(new string('a', 64), request.WorkspaceFingerprint);
            });
        }
        else { Assert.Empty(fixture.Durable.Requests); Assert.Equal(0, fixture.Fingerprint.Calls); }
        var contract = JsonSerializer.Serialize(new
        {
            commands = fixture.Commands.Select(command => new { command.FileName, command.Arguments }),
            requests = fixture.Durable.Requests.Select(request => new { request.Context, request.WorkspaceFingerprint, request.ReplayClass, request.HandlerVersion })
        });
        output.WriteLine($"DISCOVERY467_COMPAT mode={mode} durable={durable} sha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contract)))}");
    }

    private static void AssertNoDispatch(DispatchFixture fixture)
    {
        Assert.Empty(fixture.Shell.Commands);
        Assert.Empty(fixture.Durable.Requests);
        Assert.Equal(0, fixture.Fingerprint.Calls);
    }
    private void AssertSanitized(Exception error)
    {
        Assert.Contains("Test project discovery", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_base, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Source.csproj", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
        Assert.Empty(error.Data);
    }
    private string Write(string relative, string content, Encoding? encoding = null)
    {
        var path = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false, true));
        return path;
    }
    private static string CreateBase()
    {
        var path = Path.Combine(Path.GetTempPath(), "dotnet-test-discovery467", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(path, "workspace"));
        return path;
    }
    public void Dispose()
    {
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dotnet-test-discovery467")) + Path.DirectorySeparatorChar;
        var resolved = Path.GetFullPath(_base);
        if (!resolved.StartsWith(parent, StringComparison.OrdinalIgnoreCase) || (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Owned fixture cleanup escaped its root.");
        foreach (var link in _links)
        {
            var full = Path.GetFullPath(link);
            if (!full.StartsWith(resolved + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Owned link cleanup escaped its root.");
            if (Directory.Exists(full)) Directory.Delete(full, recursive: false);
        }
        Directory.Delete(resolved, recursive: true);
    }

    private sealed class DispatchFixture
    {
        public static readonly DurableOperationContext Operation = new("validation/isolated/pass/0", "test", "isolated-workspace",
            Guid.Parse("55555555-5555-5555-5555-555555555555"), Guid.Parse("66666666-6666-6666-6666-666666666666"));
        public RecordingShell Shell { get; } = new();
        public RecordingDurable Durable { get; } = new();
        public RecordingFingerprint Fingerprint { get; } = new();
        private readonly DotnetTool _tool;
        private readonly bool _durable;
        public DispatchFixture(AgentOptions options, bool durable)
        {
            _durable = durable;
            _tool = durable ? new DotnetTool(Shell, Durable, Fingerprint, options) : new DotnetTool(Shell, options);
        }
        public List<ShellCommand> Commands => _durable ? Durable.Requests.Select(request => request.Command).ToList() : Shell.Commands;
        public Task<CommandResult> RunAsync(string root, CancellationToken token) => _durable ? _tool.TestAsync(root, Operation, token) : _tool.TestAsync(root, token);
    }
    private sealed class RecordingShell : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken token)
        {
            Commands.Add(command);
            return Task.FromResult(Success());
        }
    }
    private sealed class RecordingDurable : IDurableCommandExecutor
    {
        public List<DurableCommandRequest> Requests { get; } = [];
        public Task<CommandResult> ExecuteAsync(DurableCommandRequest request, IDurableCommandDispatcher dispatcher, CancellationToken token)
        {
            Requests.Add(request);
            return Task.FromResult(Success());
        }
    }
    private sealed class RecordingFingerprint : IWorkspaceFingerprintProvider
    {
        public int Calls { get; private set; }
        public Task<string> ComputeAsync(string root, CancellationToken token) { Calls++; return Task.FromResult(new string('a', 64)); }
    }
    private static CommandResult Success() => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        FileName = "dotnet",
        ExitCode = 0,
        StandardOutput = "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1"
    };
}
