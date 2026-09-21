using System.Collections;
using System.Reflection;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class CommandDisplayAdmissionTests(ITestOutputHelper output)
{
    private static readonly string Root = Directory.GetCurrentDirectory();
    private const string SafeDenial = "Synthetic policy denial.";

    [Theory]
    [InlineData("normal")]
    [InlineData("divergent")]
    [InlineData("throwing")]
    [InlineData("poison")]
    public void CanonicalDisplay_ConsumesOnlyBoundedIndexedValues(string enumeration)
    {
        var source = new ObservedList(["build", "two words", "build"]) { Enumeration = enumeration };
        string? result = null;
        var error = Record.Exception(() => result = CommandDisplay.FormatArguments(source));
        Observe("indexed", source, error, result);
        Assert.Null(error);
        Assert.Equal("build \"two words\" build", result);
        CapturedOnce(source, 3);
    }

    [Fact]
    public void CanonicalDisplay_ReadsCallerCountOnlyOnce()
    {
        var source = new ObservedList(["build"]) { ThrowOnSecondCount = true };
        string? result = null;
        var error = Record.Exception(() => result = CommandDisplay.FormatArguments(source));
        Observe("one-count", source, error, result);
        Assert.Null(error);
        Assert.Equal("build", result);
        CapturedOnce(source, 1);
    }

    [Theory]
    [InlineData("null-list")]
    [InlineData("negative")]
    [InlineData("count")]
    [InlineData("int-max")]
    [InlineData("null-entry")]
    [InlineData("length")]
    [InlineData("aggregate")]
    [InlineData("surrogate")]
    [InlineData("non-nfc")]
    public void CanonicalDisplay_RejectsInvalidInputBeforeEnumeration(string kind)
    {
        var source = Invalid(kind);
        var error = Record.Exception(() => CommandDisplay.FormatArguments(source!));
        Observe("invalid-" + kind, source, error);
        Assert.Equal("arguments", Assert.IsType<ArgumentException>(error).ParamName);
        if (source is null) return;
        Assert.Equal(1, source.CountReads);
        Assert.Equal(0, source.Enumerations);
        Assert.Equal(kind is "negative" or "count" or "int-max" ? 0 : source.Values.Length,
            source.IndexReads);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("text")]
    [InlineData("canonical-nul")]
    [InlineData("count")]
    [InlineData("length")]
    [InlineData("aggregate")]
    [InlineData("formatted")]
    public void CanonicalDisplay_PreservesExistingTextAndExactBoundaries(string kind)
    {
        var maximumEscapedArgument = new string('"',
            CommandArgumentPolicy.MaximumAggregateArgumentCharacters / CommandArgumentPolicy.MaximumArgumentCount);
        var maximumEscapedDisplay = "\"" +
            string.Concat(Enumerable.Repeat("\\\"", maximumEscapedArgument.Length)) + "\"";
        (string[] values, string expected) = kind switch
        {
            "empty" => ([], string.Empty),
            "text" => (["", "build", "a\"b", "two words", "\t", "\n", "\u00e9", "build"],
                "\"\" build \"a\\\"b\" \"two words\" \"\t\" \"\n\" \u00e9 build"),
            // Canonical validation has always allowed NUL; hard policy rejects controls separately.
            "canonical-nul" => (["a\0b"], "a\0b"),
            "count" => (Enumerable.Repeat("a", 256).ToArray(), string.Join(' ', Enumerable.Repeat("a", 256))),
            "length" => ([new string('a', 4096)], new string('a', 4096)),
            "aggregate" => (Enumerable.Repeat(new string('a', 4096), 4).ToArray(),
                string.Join(' ', Enumerable.Repeat(new string('a', 4096), 4))),
            "formatted" => (Enumerable.Repeat(maximumEscapedArgument,
                    CommandArgumentPolicy.MaximumArgumentCount).ToArray(),
                string.Join(' ', Enumerable.Repeat(maximumEscapedDisplay,
                    CommandArgumentPolicy.MaximumArgumentCount))),
            _ => throw new ArgumentException("Unknown fixture.")
        };
        var source = new ObservedList(values);
        string? result = null;
        var error = Record.Exception(() => result = CommandDisplay.FormatArguments(source));
        Observe("valid-" + kind, source, error, result);
        Assert.Null(error);
        Assert.Equal(expected, result);
        if (kind == "formatted")
            Assert.Equal(CommandArgumentPolicy.MaximumFormattedArgumentCharacters, result!.Length);
        CapturedOnce(source, values.Length);
    }

    [Fact]
    public void NativeDisplay_StillPreservesNonNfcAndRejectsNul()
    {
        var raw = new ObservedList(["e\u0301", "two words"]) { Enumeration = "throwing" };
        var result = CommandDisplay.FormatProcessArguments(raw);
        var nonCanonical = Record.Exception(() => CommandDisplay.FormatArguments(["e\u0301"]));
        var nul = Record.Exception(() => CommandDisplay.FormatProcessArguments(["a\0b"]));
        Observe("native-semantics", raw, nonCanonical, result);
        Assert.Equal("e\u0301 \"two words\"", result);
        Assert.IsType<ArgumentException>(nonCanonical);
        Assert.IsType<ArgumentException>(nul);
        CapturedOnce(raw, 2);
    }

    public static TheoryData<string, bool> ProducerFailures => new()
    {
        { "argument", false }, { "argument", true }, { "operation", false }, { "operation", true },
        { "index", false }, { "index", true }, { "unsupported", false }, { "unsupported", true },
        { "cancellation", false }, { "cancellation", true }, { "unexpected", false }, { "unexpected", true }
    };

    [Theory]
    [MemberData(nameof(ProducerFailures))]
    public void StrictDisplay_DoesNotSwallowProducerFailures(string kind, bool index)
    {
        var expected = Failure(kind);
        var source = new ObservedList(["build"])
        {
            CountFailure = index ? null : expected,
            IndexFailure = index ? expected : null
        };
        var error = Record.Exception(() => CommandDisplay.FormatArguments(source));
        Observe("strict-producer-" + kind, source, error);
        Assert.Same(expected, error);
        Assert.Equal(0, source.Enumerations);
    }

    public static TheoryData<string, string> DeniedInputs
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var path in new[] { "shell", "docker", "routed" })
            foreach (var kind in new[] { "null-list", "negative", "count", "null-entry", "length", "aggregate",
                         "surrogate", "non-nfc", "count-failure", "index-failure" })
                data.Add(path, kind);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(DeniedInputs))]
    public async Task Denial_RemainsRejectedWhenDiagnosticInputIsInvalid(string path, string kind)
    {
        var source = Invalid(kind);
        var fixture = new DenialFixture();
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await fixture.Execute(path, source));
        Observe("denial-" + path + "-" + kind, source, error, result?.Arguments, fixture.Dispatches);
        Assert.Null(error);
        AssertRejected(result, string.Empty, fixture);
        Assert.Equal(0, source?.Enumerations ?? 0);
        if (source is not null) Assert.Equal(1, source.CountReads);
    }

    [Theory]
    [InlineData("shell", "divergent")]
    [InlineData("shell", "throwing")]
    [InlineData("shell", "poison")]
    [InlineData("docker", "divergent")]
    [InlineData("docker", "throwing")]
    [InlineData("docker", "poison")]
    [InlineData("routed", "divergent")]
    [InlineData("routed", "throwing")]
    [InlineData("routed", "poison")]
    public async Task Denial_FormatsOnlyCapturedIndexedValues(string path, string enumeration)
    {
        var source = new ObservedList(["build", "two words"]) { Enumeration = enumeration };
        var fixture = new DenialFixture();
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await fixture.Execute(path, source));
        Observe("denial-indexed-" + path, source, error, result?.Arguments, fixture.Dispatches);
        Assert.Null(error);
        AssertRejected(result, "build \"two words\"", fixture);
        CapturedOnce(source, 2);
    }

    [Theory]
    [InlineData(CommandHardPolicyReasonCodes.ExecutableNameRejected)]
    [InlineData(CommandHardPolicyReasonCodes.CapabilityRejected)]
    [InlineData(CommandHardPolicyReasonCodes.IsolationRequired)]
    [InlineData(CommandHardPolicyReasonCodes.ArgumentRejected)]
    [InlineData(CommandHardPolicyReasonCodes.EnvironmentRejected)]
    [InlineData(CommandHardPolicyReasonCodes.ArgumentPathRejected)]
    [InlineData(CommandHardPolicyReasonCodes.WorkingDirectoryRejected)]
    public async Task ShellDenial_PreservesRenderableReasonsAndSafeMessage(string reason)
    {
        var fixture = new DenialFixture();
        var source = new ObservedList(["build", "two words"]);
        var result = await fixture.Execute("shell", source, reason);
        Observe("shell-reason-" + reason, source, null, result.Arguments, fixture.Dispatches);
        AssertRejected(result, "build \"two words\"", fixture);
        Assert.Equal(SafeDenial, result.StandardError);
        CapturedOnce(source, 2);
    }

    [Theory]
    [InlineData(CommandHardPolicyReasonCodes.ArgumentsInvalid)]
    [InlineData(CommandHardPolicyReasonCodes.ArgumentsContainControlCharacters)]
    [InlineData("unknown-reason")]
    public async Task ShellDenial_NonRenderableReasonNeverReadsCaller(string reason)
    {
        var fixture = new DenialFixture();
        var source = new ObservedList(["build"]) { CountFailure = Failure("unexpected") };
        var result = await fixture.Execute("shell", source, reason);
        Observe("shell-hidden-" + reason, source, null, result.Arguments, fixture.Dispatches);
        AssertRejected(result, string.Empty, fixture);
        Assert.Equal(0, source.CountReads);
        Assert.Equal(0, source.IndexReads);
        Assert.Equal(0, source.Enumerations);
    }

    [Theory]
    [InlineData("negative")]
    [InlineData("null-entry")]
    [InlineData("non-nfc")]
    [InlineData("index-failure")]
    public async Task RealHardPolicy_CallbackMutationCannotTurnDenialIntoException(string mutation)
    {
        var source = new ObservedList(["build"]);
        var backend = new RecordingBackend();
        var validator = new DenyingValidator(() =>
        {
            if (mutation == "negative") source.ReportedCount = -1;
            if (mutation == "null-entry") source.Values[0] = null!;
            if (mutation == "non-nfc") source.Values[0] = "e\u0301";
            if (mutation == "index-failure") source.IndexFailure = Failure("operation");
        });
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [Root], AllowedExecutables = ["dotnet"] };
        var evaluator = new CommandHardPolicyEvaluator(security, backend, validator);
        var recording = new RecordingEvaluator(evaluator.Evaluate);
        var tool = new ShellTool(backend, recording);
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await tool.ExecuteAsync(
            new ShellCommand("dotnet", source, Root), CancellationToken.None));
        Observe("real-callback-" + mutation, source, error, result?.Arguments, backend.Dispatches);
        Assert.Null(error);
        Assert.Equal(CommandExecutionStatus.Rejected, result!.Status);
        Assert.Empty(result.Arguments);
        Assert.Equal(CommandHardPolicyDisposition.Deny, recording.Last!.Disposition);
        Assert.Equal(CommandHardPolicyReasonCodes.WorkingDirectoryRejected, recording.Last.ReasonCode);
        Assert.Null(recording.Last.NormalizedCommand);
        Assert.Equal(recording.Last.SafeRejectionMessage, result.StandardError);
        Assert.Equal(1, validator.Calls);
        Assert.Equal(2, source.CountReads);
        Assert.Equal(0, source.Enumerations);
        Assert.Equal(0, backend.Dispatches);
    }

    [Theory]
    [InlineData("shell", "cancellation")]
    [InlineData("shell", "unexpected")]
    [InlineData("docker", "cancellation")]
    [InlineData("docker", "unexpected")]
    [InlineData("routed", "cancellation")]
    [InlineData("routed", "unexpected")]
    public async Task RejectionDisplay_DoesNotSwallowCancellationOrUnexpectedFailures(string path, string kind)
    {
        var fixture = new DenialFixture();
        var expected = Failure(kind);
        var source = new ObservedList(["build"]) { CountFailure = expected };
        var error = await Record.ExceptionAsync(() => fixture.Execute(path, source));
        Observe("denial-propagates-" + path + "-" + kind, source, error, dispatches: fixture.Dispatches);
        Assert.Same(expected, error);
        Assert.Equal(0, fixture.Dispatches);
    }

    [Theory]
    [InlineData("non-nfc")]
    [InlineData("length")]
    [InlineData("negative")]
    public void DockerLogicalResult_StillUsesStrictCanonicalFormatting(string kind)
    {
        var source = Invalid(kind);
        var method = typeof(DockerCommandExecutionBackend).GetMethod("CreateLogicalResult",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var outer = Record.Exception(() => method.Invoke(null,
            [new ShellCommand("dotnet", source!, Root), CommandExecutionStatus.Succeeded,
                0, "output", "", TimeSpan.Zero]));
        Observe("logical-strict-" + kind, source, outer);
        var error = Assert.IsType<TargetInvocationException>(outer).InnerException;
        Assert.IsType<ArgumentException>(error);
    }

    [Fact]
    public void DockerLogicalResult_PreservesSuccessfulResultFields()
    {
        var source = new ObservedList(["build", "two words"]) { Enumeration = "throwing" };
        var method = typeof(DockerCommandExecutionBackend).GetMethod("CreateLogicalResult",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        CommandResult? result = null;
        var error = Record.Exception(() => result = (CommandResult)method.Invoke(null,
            [new ShellCommand("dotnet", source, Root), CommandExecutionStatus.Succeeded,
                0, "output", "warning", TimeSpan.FromSeconds(2)])!);
        Observe("logical-valid", source, error, result?.Arguments);
        Assert.Null(error);
        Assert.Equal(CommandExecutionStatus.Succeeded, result!.Status);
        Assert.Equal("dotnet", result.FileName);
        Assert.Equal("build \"two words\"", result.Arguments);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("output", result.StandardOutput);
        Assert.Equal("warning", result.StandardError);
        Assert.Equal(TimeSpan.FromSeconds(2), result.Duration);
        CapturedOnce(source, 2);
    }

    private void Observe(string scenario, ObservedList? source, Exception? error,
        string? result = null, int dispatches = 0) => output.WriteLine(JsonSerializer.Serialize(new
        {
            scenario, source?.CountReads, source?.IndexReads, source?.Enumerations, source?.Moves,
            error = error?.GetType().Name, resultLength = result?.Length, dispatches
        }));

    private static void CapturedOnce(ObservedList source, int count)
    {
        Assert.Equal(1, source.CountReads);
        Assert.Equal(count, source.IndexReads);
        Assert.Equal(Enumerable.Range(0, count), source.Indices);
        Assert.Equal(0, source.Enumerations);
        Assert.Equal(0, source.Moves);
    }

    private static void AssertRejected(CommandResult? result, string expected, DenialFixture fixture)
    {
        Assert.NotNull(result);
        Assert.Equal(CommandExecutionStatus.Rejected, result.Status);
        Assert.Equal(expected, result.Arguments);
        Assert.NotEmpty(result.StandardError);
        Assert.Null(result.ExitCode);
        Assert.Empty(result.StandardOutput);
        Assert.Equal(0, fixture.Dispatches);
        Assert.Equal(0, fixture.IdentityCalls);
    }

    private static ObservedList? Invalid(string kind) => kind switch
    {
        "null-list" => null,
        "negative" => new(["build"]) { ReportedCount = -1 },
        "count" => new(["build"]) { ReportedCount = 257 },
        "int-max" => new(["build"]) { ReportedCount = int.MaxValue },
        "null-entry" => new([null!]),
        "length" => new([new string('x', 4097)]),
        "aggregate" => new([new string('x', 4096), new string('x', 4096), new string('x', 4096),
            new string('x', 4096), "x"]),
        "surrogate" => new(["\uD800"]),
        "non-nfc" => new(["e\u0301"]),
        "count-failure" => new(["build"]) { CountFailure = Failure("unsupported") },
        "index-failure" => new(["build"]) { IndexFailure = Failure("index") },
        _ => throw new ArgumentException("Unknown invalid fixture.")
    };

    private static Exception Failure(string kind) => kind switch
    {
        "argument" => new ArgumentException("Synthetic producer failure."),
        "operation" => new InvalidOperationException("Synthetic producer failure."),
        "index" => new IndexOutOfRangeException("Synthetic producer failure."),
        "unsupported" => new NotSupportedException("Synthetic producer failure."),
        "cancellation" => new OperationCanceledException("Synthetic producer cancellation."),
        "unexpected" => new FormatException("Synthetic unexpected producer failure."),
        _ => throw new ArgumentException("Unknown exception fixture.")
    };

    private sealed class ObservedList(string[] values) : IReadOnlyList<string>
    {
        public string[] Values { get; } = values;
        public int? ReportedCount { get; set; }
        public bool ThrowOnSecondCount { get; init; }
        public Exception? CountFailure { get; init; }
        public Exception? IndexFailure { get; set; }
        public string Enumeration { get; init; } = "normal";
        public int CountReads { get; private set; }
        public int IndexReads { get; private set; }
        public int Enumerations { get; private set; }
        public int Moves { get; private set; }
        public List<int> Indices { get; } = [];
        public int Count
        {
            get
            {
                CountReads++;
                if (CountFailure is not null) throw CountFailure;
                if (ThrowOnSecondCount && CountReads > 1) throw new InvalidOperationException("Count reread.");
                return ReportedCount ?? Values.Length;
            }
        }
        public string this[int index]
        {
            get
            {
                IndexReads++;
                Indices.Add(index);
                if (IndexFailure is not null) throw IndexFailure;
                return Values[index];
            }
        }
        public IEnumerator<string> GetEnumerator()
        {
            Enumerations++;
            if (Enumeration == "throwing") throw new InvalidOperationException("Enumeration forbidden.");
            return Enumerate().GetEnumerator();
        }
        private IEnumerable<string> Enumerate()
        {
            if (Enumeration == "poison")
            {
                // Bound the RED fixture; never leave a truly infinite enumerator in the runner.
                for (var index = 0; index < 33; index++) { Moves++; yield return "poison"; }
                Moves++;
                throw new InvalidOperationException("Bounded poison enumeration exhausted.");
            }
            foreach (var value in Enumeration == "divergent" ? new[] { "unapproved" } : Values)
            {
                Moves++;
                yield return value;
            }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class RecordingBackend : ICommandExecutionBackend
    {
        public int Dispatches { get; private set; }
        public string Name => "denial-display-test";
        public bool IsIsolated(string executable) => true;
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            Dispatches++;
            throw new InvalidOperationException("Denied command reached backend.");
        }
    }

    private sealed class RecordingEvaluator(Func<ShellCommand, CommandHardPolicyEvaluation> evaluate)
        : ICommandHardPolicyEvaluator
    {
        public CommandHardPolicyEvaluation? Last { get; private set; }
        public CommandHardPolicyEvaluation Evaluate(ShellCommand command) => Last = evaluate(command);
    }

    private sealed class DenyingValidator(Action mutate) : IProjectPathValidator
    {
        public int Calls { get; private set; }
        public string ValidateAndNormalize(string projectPath)
        {
            Calls++;
            mutate();
            throw new UnauthorizedAccessException("Synthetic path denial.");
        }
        public string ResolveContainedPath(string projectPath, string relativePath) =>
            throw new InvalidOperationException("Denied path must not resolve arguments.");
    }

    private sealed class DenialFixture : IProcessRunner, IHostExecutableIdentityProvider,
        IDockerExecutableIdentityProvider
    {
        private readonly RecordingBackend _backend = new();
        public int Dispatches => _backend.Dispatches + _processCalls;
        public int IdentityCalls { get; private set; }
        private int _processCalls;
        public Task<CommandResult> Execute(string path, IReadOnlyList<string>? arguments,
            string reason = CommandHardPolicyReasonCodes.CapabilityRejected)
        {
            var command = new ShellCommand(path == "docker" ? "git" : "dotnet", arguments!, Root);
            if (path == "shell")
                return new ShellTool(_backend, new RecordingEvaluator(_ => new CommandHardPolicyEvaluation(
                    CommandHardPolicyDisposition.Deny, null, CommandHardPolicyContract.CurrentSchemaVersion,
                    reason, SafeDenial))).ExecuteAsync(command, CancellationToken.None);
            var execution = new AgentExecutionOptions { Backend = "unsupported-synthetic" };
            var docker = new DockerCommandExecutionBackend(execution, new AgentOptions { WorkspaceRoot = Root },
                new AgentSecurityOptions { AllowedWorkspaceRoots = [Root] }, this,
                dockerExecutableIdentityProvider: this);
            return path == "docker"
                ? docker.ExecuteAsync(command, CancellationToken.None)
                : new RoutedCommandExecutionBackend(execution, new HostCommandExecutionBackend(this, this), docker)
                    .ExecuteAsync(command, CancellationToken.None);
        }
        public Task<CommandResult> RunAsync(ProcessInvocation invocation, ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup, CancellationToken cancellationToken)
        {
            _processCalls++;
            throw new InvalidOperationException("Denied command reached process runner.");
        }
        public HostExecutableIdentity ResolveAndVerify(string executableName)
        {
            IdentityCalls++;
            throw new InvalidOperationException("Denied command reached host identity provider.");
        }
        public DockerExecutableIdentity ResolveAndVerify()
        {
            IdentityCalls++;
            throw new InvalidOperationException("Denied command reached Docker identity provider.");
        }
    }
}
