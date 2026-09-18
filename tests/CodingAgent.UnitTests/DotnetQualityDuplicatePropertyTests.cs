using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DotnetQualityDuplicatePropertyTests
{
    private static readonly string[] Members = ["restore", "build", "test", "format", "lint", "requiredGates"];
    private static readonly string[] Routes = ["restore", "build", "test", "gates"];
    private static readonly string[] Aliases = ["exact", "case", "escaped"];
    private static readonly DurableOperationContext Operation = new("validation/configuration", "quality", "owned-workspace",
        Guid.Parse("936d67f9-6e3f-409a-8961-a5bf6fdc6f80"), Guid.Parse("7d32fb09-c806-472d-8cac-5412cf7e03aa"));
    private const string Sentinel = "private-configuration-sentinel";

    public static IEnumerable<object[]> RoutesAndModes()
    {
        foreach (var route in Routes)
        foreach (var durable in new[] { false, true })
            yield return [route, durable];
    }
    public static IEnumerable<object[]> DuplicateCases()
    {
        foreach (var member in Members)
        foreach (var alias in Aliases)
        foreach (var row in RoutesAndModes())
            yield return [member, alias, row[0], row[1]];
    }
    public static IEnumerable<object[]> SingleDeclarations()
    {
        foreach (var alias in Aliases)
        foreach (var row in RoutesAndModes())
            yield return [alias, row[0], row[1]];
    }
    public static IEnumerable<object[]> IdenticalDuplicates()
    {
        foreach (var member in Members)
        foreach (var durable in new[] { false, true })
            yield return [member, durable];
    }
    public static IEnumerable<object[]> OptionalConfigurations()
    {
        foreach (var absent in new[] { false, true })
        foreach (var row in RoutesAndModes())
            yield return [absent, row[0], row[1]];
    }
    public static IEnumerable<object[]> UnknownFields()
    {
        foreach (var kind in new[] { "top-level-duplicates", "nested-known-names", "string-content" })
        foreach (var row in RoutesAndModes())
            yield return [kind, row[0], row[1]];
    }

    [Theory]
    [MemberData(nameof(DuplicateCases))]
    public async Task DuplicateKnownMemberIsRejectedBeforeAnyDispatch(string member, string alias, string route, bool durable)
    {
        // Each final value is otherwise admissible: rejection must not depend on argument validation.
        // In particular, a second requiredGates=[] must not erase the previously declared checks.
        var json = Configuration("exact", Quoted(Name(member, alias)) + ":" + Value(member, replacement: true));
        using var fixture = new OwnedConfiguration(json);
        var execution = new RecordingExecution();
        var error = await Record.ExceptionAsync(() => Run(execution, fixture.Root, route, durable));
        AssertRejected(error, execution, fixture.Root);
        Assert.Equal(json, File.ReadAllText(Path.Combine(fixture.Root, "codingagent.json")));
    }

    [Theory]
    [MemberData(nameof(IdenticalDuplicates))]
    public async Task IdenticalKnownDeclarationsAreStillAmbiguous(string member, bool durable)
    {
        using var fixture = new OwnedConfiguration(Configuration("exact", Quoted(member) + ":" + Value(member)));
        var execution = new RecordingExecution();
        var error = await Record.ExceptionAsync(() => Run(execution, fixture.Root, "gates", durable));
        AssertRejected(error, execution, fixture.Root);
    }

    [Theory]
    [MemberData(nameof(SingleDeclarations))]
    public async Task SingleKnownDeclarationKeepsAliasesCommandsAndRequiredGateOrder(string alias, string route, bool durable)
    {
        using var fixture = new OwnedConfiguration(Configuration(alias));
        var execution = new RecordingExecution();
        var results = await Run(execution, fixture.Root, route, durable);
        AssertHealthy(results, execution, fixture.Root, route, durable, configured: true);
    }

    [Theory]
    [MemberData(nameof(UnknownFields))]
    public async Task IgnoredExtensionsRetainExistingCompatibility(string kind, string route, bool durable)
    {
        var extension = kind switch
        {
            "top-level-duplicates" => "\"extension\":1,\"extension\":2,\"EXTENSION\":3",
            "nested-known-names" => "\"extension\":{\"requiredGates\":[\"format\"],\"requiredGates\":[],\"restore\":[],\"RESTORE\":[]}",
            "string-content" => "\"extension\":\"\\\"requiredGates\\\":[],\\\"requiredGates\\\":[]\"",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        using var fixture = new OwnedConfiguration(Configuration("exact", extension));
        var execution = new RecordingExecution();
        var results = await Run(execution, fixture.Root, route, durable);
        AssertHealthy(results, execution, fixture.Root, route, durable, configured: true);
    }

    [Theory]
    [MemberData(nameof(RoutesAndModes))]
    public async Task PreCancelledCallKeepsCancellationInsteadOfParsingAmbiguity(string route, bool durable)
    {
        using var fixture = new OwnedConfiguration(Configuration("exact", "\"requiredGates\":[]"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var execution = new RecordingExecution();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Run(execution, fixture.Root, route, durable, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertNoWork(execution);
    }

    [Theory]
    [MemberData(nameof(OptionalConfigurations))]
    public async Task AbsentOrEmptyObjectKeepsOptionalConfigurationBehavior(bool absent, string route, bool durable)
    {
        using var fixture = new OwnedConfiguration(absent ? null : "{}");
        var execution = new RecordingExecution();
        var results = await Run(execution, fixture.Root, route, durable);
        AssertHealthy(results, execution, fixture.Root, route, durable, configured: false);
    }

    private static string Name(string member, string alias) => alias switch
    {
        "exact" => member,
        "case" => member.ToUpperInvariant(),
        "escaped" => "\\u" + ((int)member[0]).ToString("x4", System.Globalization.CultureInfo.InvariantCulture) + member[1..],
        _ => throw new ArgumentOutOfRangeException(nameof(alias))
    };
    private static string Quoted(string value) => "\"" + value + "\"";
    private static string Value(string member, bool replacement = false) => member switch
    {
        "requiredGates" => replacement ? "[]" : "[\"format\",\"lint\"]",
        "format" => replacement ? "[\"format\",\"--verify-no-changes\"]" : "[\"format\",\"whitespace\",\"--verify-no-changes\"]",
        "lint" => replacement ? "[\"format\",\"--verify-no-changes\"]" : "[\"format\",\"style\",\"--verify-no-changes\"]",
        _ => "[" + Quoted(member) + (replacement ? ",\"--nologo\"]" : ",\"--verbosity\",\"quiet\"]")
    };
    private static string Configuration(string alias, string? additional = null) =>
        "{" + string.Join(",", Members.Select(member => Quoted(Name(member, alias)) + ":" + Value(member))) +
        ",\"privateNote\":" + Quoted(Sentinel) + (additional is null ? "" : "," + additional) + "}";

    private static void AssertRejected(Exception? error, RecordingExecution execution, string root)
    {
        AssertNoWork(execution);
        var rejected = Assert.IsType<InvalidOperationException>(error);
        Assert.Equal("codingagent.json 格式无效。", rejected.Message);
        Assert.Null(rejected.InnerException);
        Assert.Empty(rejected.Data);
        Assert.DoesNotContain(Sentinel, rejected.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(root, rejected.ToString(), StringComparison.Ordinal);
    }
    private static void AssertNoWork(RecordingExecution execution)
    {
        Assert.Empty(execution.Commands);
        Assert.Empty(execution.Requests);
        Assert.Equal(0, execution.ShellCalls);
        Assert.Equal(0, execution.FingerprintCalls);
    }
    private static async Task<IReadOnlyDictionary<string, CommandResult>> Run(
        RecordingExecution execution, string root, string route, bool durable, CancellationToken token = default)
    {
        var tool = durable ? new DotnetTool(execution, execution, execution) : new DotnetTool(execution);
        if (route == "gates") return durable ? await tool.RunConfiguredQualityGatesAsync(root, Operation, token)
            : await tool.RunConfiguredQualityGatesAsync(root, token);
        var result = route switch
        {
            "restore" => durable ? await tool.RestoreAsync(root, Operation, token) : await tool.RestoreAsync(root, token),
            "build" => durable ? await tool.BuildAsync(root, Operation, token) : await tool.BuildAsync(root, token),
            "test" => durable ? await tool.TestAsync(root, Operation, token) : await tool.TestAsync(root, token),
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };
        return new Dictionary<string, CommandResult> { [route] = result };
    }
    private static void AssertHealthy(IReadOnlyDictionary<string, CommandResult> results, RecordingExecution execution,
        string root, string route, bool durable, bool configured)
    {
        string[] keys = route == "gates" ? configured ? ["format", "lint"] : [] : [route];
        Assert.Equal(keys, results.Keys);
        Assert.All(results.Values, result => Assert.True(result.IsSuccess));
        if (route == "test")
        {
            Assert.Equal(1, results[route].TotalTests);
            Assert.Equal(1, results[route].PassedTests);
            Assert.Equal(0, results[route].FailedTests);
        }
        Assert.Equal(keys.Length, execution.Commands.Count);
        Assert.Equal(durable ? keys.Length : 0, execution.Requests.Count);
        Assert.Equal(durable ? keys.Length : 0, execution.FingerprintCalls);
        Assert.Equal(durable ? 0 : keys.Length, execution.ShellCalls);
        for (var i = 0; i < keys.Length; i++)
        {
            string[] arguments = route == "gates" ? ["format", i == 0 ? "whitespace" : "style", "--verify-no-changes"]
                : configured ? [route, "--verbosity", "quiet"] : [route, "--nologo"];
            Assert.Equal("dotnet", execution.Commands[i].FileName);
            Assert.Equal(root, execution.Commands[i].WorkingDirectory);
            Assert.Equal(arguments, execution.Commands[i].Arguments);
            if (!durable) continue;
            var request = execution.Requests[i];
            Assert.Equal(Operation.NodeKey, request.Context.NodeKey);
            Assert.Equal(Operation.WorkingDirectoryIdentity, request.Context.WorkingDirectoryIdentity);
            Assert.Equal(Operation.WorkspaceId, request.Context.WorkspaceId);
            Assert.Equal(Operation.WorkspaceGeneration, request.Context.WorkspaceGeneration);
            Assert.Equal(route == "gates" ? "quality/" + keys[i] : "quality", request.Context.ActionKey);
            Assert.Equal(route is "restore" or "build" ? DurableReplayClass.VerifyThenRetry : DurableReplayClass.Never, request.ReplayClass);
            Assert.Equal(new string('a', 64), request.WorkspaceFingerprint);
            Assert.Equal("dotnet-tool-command/v3", request.HandlerVersion);
        }
    }

    private sealed class RecordingExecution : IShellTool, IDurableCommandExecutor, IWorkspaceFingerprintProvider
    {
        public List<ShellCommand> Commands { get; } = [];
        public List<DurableCommandRequest> Requests { get; } = [];
        public int ShellCalls { get; private set; }
        public int FingerprintCalls { get; private set; }
        private Task<CommandResult> Dispatch(ShellCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new CommandResult
            {
                FileName = "dotnet", Arguments = string.Join(" ", command.Arguments), Status = CommandExecutionStatus.Succeeded,
                ExitCode = 0, StandardOutput = "Passed! Failed: 0, Passed: 1, Skipped: 0, Total: 1"
            });
        }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken token)
        {
            ShellCalls++;
            return Dispatch(command);
        }
        public Task<CommandResult> ExecuteAsync(DurableCommandRequest request, IDurableCommandDispatcher dispatcher, CancellationToken token)
        {
            Requests.Add(request);
            return Dispatch(request.Command);
        }
        public Task<string> ComputeAsync(string root, CancellationToken token)
        {
            FingerprintCalls++;
            return Task.FromResult(new string('a', 64));
        }
    }
    private sealed class OwnedConfiguration : IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-dotnet-durability-tests"));
        public string Root { get; }
        public OwnedConfiguration(string? json)
        {
            Root = Path.Combine(_parent, "duplicate-properties-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            if (json is not null) File.WriteAllText(Path.Combine(Root, "codingagent.json"), json, new UTF8Encoding(false));
        }
        public void Dispose()
        {
            var resolved = Path.GetFullPath(Root);
            if (!resolved.StartsWith(_parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(resolved), _parent, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing cleanup outside the owned fixture directory.");
            File.Delete(Path.Combine(resolved, "codingagent.json"));
            Directory.Delete(resolved, recursive: false);
        }
    }
}
