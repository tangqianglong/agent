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

public sealed class DotnetQualityConfigurationAdmissionTests(ITestOutputHelper output) : IDisposable
{
    private const string Canary = "PRIVATE_QUALITY_CONFIG_520";
    private const string Config = """
        {"restore":["restore","--nologo","--verbosity","minimal"],"build":["build","--nologo","--configuration","Release"],"test":["test","--nologo","--filter","Category=Unit"],"format":["format","--verify-no-changes"],"lint":["format","analyzers","--verify-no-changes"],"requiredGates":[" RESTORE ","build","test","FORMAT","format","lint"],"note":"café🙂"}
        """;
    private readonly string _base = CreateBase();
    private readonly List<string> _links = [];
    private string Root => Path.Combine(_base, "workspace");
    private string ConfigurationPath => Path.Combine(Root, "codingagent.json");

    private static IEnumerable<object[]> Cases(params string[] modes)
    {
        foreach (var mode in modes)
            foreach (var route in new[] { "restore", "build", "test", "gates" })
                foreach (var durable in new[] { false, true })
                    yield return [mode, route, durable];
    }

    public static IEnumerable<object[]> RejectedInputs() => Cases("oversize", "locked", "directory", "invalid-utf8", "invalid-utf16",
        "malformed-json", "null-root", "null-gates", "null-gate", "unknown-gate", "wrong-gates-type", "array-root");

    [Theory]
    [MemberData(nameof(RejectedInputs))]
    public async Task UninspectableConfigurationCannotDispatchOrBecomeOptional(string mode, string route, bool durable)
    {
        var fixture = new DispatchFixture(new AgentOptions { MaxIndexFileBytes = 1024 }, durable);
        if (mode == "directory") Directory.CreateDirectory(ConfigurationPath);
        else
        {
            var text = mode switch
            {
                "oversize" => Config + new string(' ', 2048),
                "malformed-json" => "{\"note\":\"" + Canary + "\",?}",
                "null-root" => "null",
                "null-gates" => "{\"requiredGates\":null}",
                "null-gate" => "{\"requiredGates\":[null]}",
                "unknown-gate" => "{\"requiredGates\":[\"" + Canary + "\"]}",
                "wrong-gates-type" => "{\"requiredGates\":\"" + Canary + "\"}",
                "array-root" => "[]",
                _ => Config
            };
            Write(text);
            if (mode == "invalid-utf8")
                File.WriteAllBytes(ConfigurationPath, [.. Encoding.UTF8.GetBytes(Config[..^1] + ",\"private\":\"" + Canary), 0xff, .. "\"}"u8.ToArray()]);
            if (mode == "invalid-utf16")
            {
                var encoding = new UnicodeEncoding(false, true, true);
                File.WriteAllBytes(ConfigurationPath, [.. encoding.GetPreamble(), .. encoding.GetBytes(Config[..^1] + ",\"private\":\"" + Canary), 0x00, 0xd8, .. encoding.GetBytes("\"}")]);
            }
        }
        var before = mode == "directory" ? null : File.ReadAllBytes(ConfigurationPath);
        Exception? error;
        using (var locked = mode == "locked" ? new FileStream(ConfigurationPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            error = await Record.ExceptionAsync(() => fixture.RunAsync(route, Root, CancellationToken.None));
        output.WriteLine($"CONFIG520_REJECT mode={mode} route={route} durable={durable} shell={fixture.Shell.Commands.Count} requests={fixture.Durable.Requests.Count} fingerprints={fixture.Fingerprint.Calls} error={error?.GetType().Name ?? "none"}");
        if (before is not null) Assert.Equal(before, File.ReadAllBytes(ConfigurationPath));
        else Assert.True(Directory.Exists(ConfigurationPath));
        if (mode is "oversize" or "locked" or "directory" or "invalid-utf8" or "invalid-utf16")
            AssertSanitized(Assert.IsType<IOException>(error));
        else AssertSanitized(Assert.IsType<InvalidOperationException>(error));
        AssertNoDispatch(fixture);
    }

    public static IEnumerable<object[]> LinkedInputs() => Cases("root-junction", "ancestor-junction", "configuration-directory-junction");

    [Theory]
    [MemberData(nameof(LinkedInputs))]
    public async Task PresentLinkedConfigurationCannotExtendCommandAuthority(string mode, string route, bool durable)
    {
        var outside = Path.Combine(_base, "outside");
        var target = mode == "ancestor-junction" ? Path.Combine(outside, "nested") : outside;
        Directory.CreateDirectory(target);
        var outsideConfig = Path.Combine(target, "codingagent.json");
        File.WriteAllText(outsideConfig, Config, new UTF8Encoding(false, true));
        var before = File.ReadAllBytes(outsideConfig);
        var link = mode == "configuration-directory-junction" ? ConfigurationPath : Path.Combine(_base, "link");
        _links.Add(link);
        Assert.True(FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(link, outside),
            "Owned directory-link fixture must actually exist; link coverage cannot silently pass without a link.");
        var root = mode == "configuration-directory-junction" ? Root : mode == "ancestor-junction" ? Path.Combine(link, "nested") : link;
        var fixture = new DispatchFixture(new AgentOptions(), durable);
        var error = await Record.ExceptionAsync(() => fixture.RunAsync(route, root, CancellationToken.None));
        output.WriteLine($"CONFIG520_LINK mode={mode} route={route} durable={durable} shell={fixture.Shell.Commands.Count} requests={fixture.Durable.Requests.Count} error={error?.GetType().Name ?? "none"}");
        Assert.Equal(before, File.ReadAllBytes(outsideConfig));
        AssertSanitized(Assert.IsType<UnauthorizedAccessException>(error));
        AssertNoDispatch(fixture);
    }

    public static IEnumerable<object[]> CanceledInputs() => Cases("absent", "present", "malformed");

    [Theory]
    [MemberData(nameof(CanceledInputs))]
    public async Task PreCanceledAdmissionCannotReadOrDispatch(string mode, string route, bool durable)
    {
        if (mode != "absent") Write(mode == "present" ? Config : "{malformed " + Canary);
        var fixture = new DispatchFixture(new AgentOptions(), durable);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunAsync(route, Root, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertNoDispatch(fixture);
    }

    public static IEnumerable<object[]> CapturedInputs() => Cases("captured-limit");

    [Theory]
    [MemberData(nameof(CapturedInputs))]
    public async Task ConfigurationByteLimitIsCapturedAtConstruction(string mode, string route, bool durable)
    {
        Assert.Equal("captured-limit", mode);
        Write(Config);
        var options = new AgentOptions { MaxIndexFileBytes = 64 };
        var fixture = new DispatchFixture(options, durable);
        options.MaxIndexFileBytes = 100_000;
        var error = await Assert.ThrowsAsync<IOException>(() => fixture.RunAsync(route, Root, CancellationToken.None));
        AssertSanitized(error);
        AssertNoDispatch(fixture);
    }

    public static IEnumerable<object[]> AdmittedInputs() => Cases("absent", "empty", "nullable-commands", "case-and-extension",
        "utf8", "utf8-bom", "utf16-le", "utf16-be", "utf32-le", "utf32-be", "exact-limit");

    [Theory]
    [MemberData(nameof(AdmittedInputs))]
    public async Task HealthyConfigurationPreservesCommandsAndDurableIdentity(string mode, string route, bool durable)
    {
        var configured = mode is not ("absent" or "empty" or "nullable-commands");
        var text = mode switch
        {
            "empty" => "{}",
            "nullable-commands" => "{\"restore\":null,\"build\":null,\"test\":null,\"format\":null,\"lint\":null}",
            "case-and-extension" => Config.Replace("\"restore\":", "\"RESTORE\":", StringComparison.Ordinal)
                .Replace("\"requiredGates\":", "\"REQUIREDGATES\":", StringComparison.Ordinal),
            _ => Config
        };
        var encoding = mode switch
        {
            "utf8-bom" => (Encoding)new UTF8Encoding(true, true),
            "utf16-le" => new UnicodeEncoding(false, true, true),
            "utf16-be" => new UnicodeEncoding(true, true, true),
            "utf32-le" => new UTF32Encoding(false, true, true),
            "utf32-be" => new UTF32Encoding(true, true, true),
            _ => new UTF8Encoding(false, true)
        };
        if (mode != "absent") Write(text, encoding);
        var before = mode == "absent" ? null : File.ReadAllBytes(ConfigurationPath);
        var options = new AgentOptions { MaxIndexFileBytes = mode == "exact-limit" ? before!.Length : 10_000 };
        var fixture = new DispatchFixture(options, durable);
        await fixture.RunAsync(route, Root, CancellationToken.None);
        if (before is not null) Assert.Equal(before, File.ReadAllBytes(ConfigurationPath));
        else Assert.False(File.Exists(ConfigurationPath));
        string[][] expected = route switch
        {
            "gates" => configured ? [["format", "--verify-no-changes"], ["format", "analyzers", "--verify-no-changes"]] : [],
            "restore" when configured => [["restore", "--nologo", "--verbosity", "minimal"]],
            "build" when configured => [["build", "--nologo", "--configuration", "Release"]],
            "test" when configured => [["test", "--nologo", "--filter", "Category=Unit"]],
            _ => [[route, "--nologo"]]
        };
        Assert.Equal(expected.Length, fixture.Commands.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal("dotnet", fixture.Commands[i].FileName);
            Assert.Equal(Root, fixture.Commands[i].WorkingDirectory);
            Assert.Equal(expected[i], fixture.Commands[i].Arguments);
        }
        if (durable)
        {
            Assert.Empty(fixture.Shell.Commands);
            Assert.Equal(expected.Length, fixture.Fingerprint.Calls);
            for (var i = 0; i < fixture.Durable.Requests.Count; i++)
            {
                var request = fixture.Durable.Requests[i];
                var context = route == "gates" ? DispatchFixture.Operation.ForAction($"quality/{(i == 0 ? "format" : "lint")}") : DispatchFixture.Operation;
                Assert.Equal(context, request.Context);
                Assert.Equal(route is "restore" or "build" ? DurableReplayClass.VerifyThenRetry : DurableReplayClass.Never, request.ReplayClass);
                Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
                Assert.Equal(new string('a', 64), request.WorkspaceFingerprint);
            }
        }
        else { Assert.Empty(fixture.Durable.Requests); Assert.Equal(0, fixture.Fingerprint.Calls); }
        var contract = JsonSerializer.Serialize(new
        {
            commands = fixture.Commands.Select(command => new { command.FileName, command.Arguments }),
            requests = fixture.Durable.Requests.Select(request => new { request.Context, request.WorkspaceFingerprint, request.ReplayClass, request.HandlerVersion })
        });
        output.WriteLine($"CONFIG520_COMPAT mode={mode} route={route} durable={durable} sha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contract)))}");
    }

    private void AssertSanitized(Exception error)
    {
        Assert.Contains("codingagent.json", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_base, error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
        Assert.Empty(error.Data);
    }
    private static void AssertNoDispatch(DispatchFixture fixture)
    {
        Assert.Empty(fixture.Shell.Commands);
        Assert.Empty(fixture.Durable.Requests);
        Assert.Equal(0, fixture.Fingerprint.Calls);
    }
    private void Write(string content, Encoding? encoding = null) => File.WriteAllText(ConfigurationPath, content, encoding ?? new UTF8Encoding(false, true));
    private static string CreateBase()
    {
        var path = Path.Combine(Path.GetTempPath(), "dotnet-quality-admission520", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(path, "workspace"));
        return path;
    }
    public void Dispose()
    {
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dotnet-quality-admission520")) + Path.DirectorySeparatorChar;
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
        public static readonly DurableOperationContext Operation = new("validation/isolated/pass/0", "quality", "isolated-workspace",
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
        public async Task RunAsync(string route, string root, CancellationToken token)
        {
            if (route == "gates")
            {
                var results = _durable ? await _tool.RunConfiguredQualityGatesAsync(root, Operation, token) : await _tool.RunConfiguredQualityGatesAsync(root, token);
                Assert.All(results.Values, result => Assert.True(result.IsSuccess));
                return;
            }
            var result = (route, _durable) switch
            {
                ("restore", false) => await _tool.RestoreAsync(root, token),
                ("restore", true) => await _tool.RestoreAsync(root, Operation, token),
                ("build", false) => await _tool.BuildAsync(root, token),
                ("build", true) => await _tool.BuildAsync(root, Operation, token),
                ("test", false) => await _tool.TestAsync(root, token),
                ("test", true) => await _tool.TestAsync(root, Operation, token),
                _ => throw new InvalidOperationException("Unknown fixture route.")
            };
            Assert.True(result.IsSuccess);
        }
    }
    private sealed class RecordingShell : IShellTool
    {
        public List<ShellCommand> Commands { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken token) { Commands.Add(command); return Task.FromResult(Success()); }
    }
    private sealed class RecordingDurable : IDurableCommandExecutor
    {
        public List<DurableCommandRequest> Requests { get; } = [];
        public Task<CommandResult> ExecuteAsync(DurableCommandRequest request, IDurableCommandDispatcher dispatcher, CancellationToken token)
        { Requests.Add(request); return Task.FromResult(Success()); }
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
