using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class ProcessArgumentSnapshotTests(ITestOutputHelper output)
{
    private const string IndexedToken = "ARG-SNAPSHOT-INDEX";
    private const string EnumeratedToken = "ARG-SNAPSHOT-ENUM";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedVector_DispatchesIndexedNotEnumeratedValues(bool host)
    {
        var source = NativeVector(0);
        var (error, result) = await Probe(source, source, host);
        AssertSuccess(error, result);
        AssertSingleObservation(source);
        Assert.DoesNotContain(EnumeratedToken, result!.Arguments, StringComparison.Ordinal);
        Assert.Contains(IndexedToken, result.Arguments, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SeparateNativeVector_DoesNotDispatchAlternateEnumeration(int kind)
    {
        var source = NativeVector(kind);
        var (error, result) = await Probe(Canary(IndexedToken).Arguments, source);
        AssertSuccess(error, result);
        AssertSingleObservation(source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedSingleObservationSource_IsNotRevisited(bool host)
    {
        var source = NativeVector(0, single: true);
        var (error, result) = await Probe(source, source, host);
        AssertSuccess(error, result);
        AssertSingleObservation(source);
    }

    [Fact]
    public async Task SeparateSingleObservationSources_AreEachCapturedOnce()
    {
        var logical = NativeVector(0, single: true);
        var native = NativeVector(0, single: true);
        var (error, result) = await Probe(logical, native);
        AssertSuccess(error, result);
        AssertSingleObservation(logical);
        AssertSingleObservation(native);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void RawDisplay_FormatsIndexedRawText(int kind)
    {
        var value = RawValue(kind);
        var source = new ObservedVector([value], [EnumeratedToken]);
        string? formatted = null;
        var error = Record.Exception(() => formatted = CommandDisplay.FormatProcessArguments(source));
        Observe("display", error, null, [source], formatted: formatted);
        Assert.Null(error);
        Assert.Equal(value.Length == 0 ? "\"\"" : value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value, formatted);
        AssertSingleObservation(source);
    }

    [Fact]
    public void RawDisplay_DistinguishesDifferentLogicalArgumentVectors()
    {
        var single = CommandDisplay.FormatProcessArguments(["a b"]);
        var split = CommandDisplay.FormatProcessArguments(["\"a", "b\""]);
        var empty = CommandDisplay.FormatProcessArguments([string.Empty]);
        var none = CommandDisplay.FormatProcessArguments([]);

        Assert.Equal("\"a b\"", single);
        Assert.Equal("\"\\\"a\" \"b\\\"\"", split);
        Assert.NotEqual(single, split);
        Assert.Equal("\"\"", empty);
        Assert.NotEqual(none, empty);
    }

    [Fact]
    public void RawDisplay_DoesNotRevisitSingleObservationSource()
    {
        var source = new ObservedVector([IndexedToken], [EnumeratedToken], single: true);
        string? formatted = null;
        var error = Record.Exception(() => formatted = CommandDisplay.FormatProcessArguments(source));
        Observe("display-single", error, null, [source], formatted: formatted);
        Assert.Null(error);
        Assert.Equal(IndexedToken, formatted);
        AssertSingleObservation(source);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void GitGuard_CopiesAdmittedIndexedValues(int kind)
    {
        var source = NativeVector(kind);
        ProcessStartInfo? start = null;
        var error = Record.Exception(() => start = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(source)));
        Observe("git", error, null, [source], copied: start?.ArgumentList.ToArray());
        Assert.Null(error);
        Assert.Equal(Canary(IndexedToken).Arguments, start!.ArgumentList);
        AssertSingleObservation(source);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void GitGuard_RejectsInvalidIndexedInputBeforeEnumeration(int kind)
    {
        var source = InvalidVector(kind);
        var error = Record.Exception(() => GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(source!)));
        Observe("git-invalid", error, null, [source]);
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal("command.Arguments", rejected.ParamName);
        Assert.Equal(0, source?.EnumerationCalls ?? 0);
        if (kind is 1 or 2) Assert.All(source!.IndexReads, reads => Assert.Equal(0, reads));
    }

    [Fact]
    public void GitGuard_CapturesSingleObservationSourceOnce()
    {
        var source = NativeVector(0, single: true);
        ProcessStartInfo? start = null;
        var error = Record.Exception(() => start = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(source)));
        Observe("git-single", error, null, [source], copied: start?.ArgumentList.ToArray());
        Assert.Null(error);
        Assert.Equal(Canary(IndexedToken).Arguments, start!.ArgumentList);
        AssertSingleObservation(source);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Runner_RejectsInvalidNativeIndexedInputBeforeEnumeration(int kind)
    {
        var source = InvalidVector(kind);
        var (error, result) = await Probe(Canary(IndexedToken).Arguments, source!);
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal("invocation.Arguments", rejected.ParamName);
        Assert.Null(result);
        Assert.Equal(0, source?.EnumerationCalls ?? 0);
        if (kind is 1 or 2) Assert.All(source!.IndexReads, reads => Assert.Equal(0, reads));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryNativeVector_RemainsValid(bool host)
    {
        var source = Canary(IndexedToken).Arguments;
        var (error, result) = await Probe(source, source, host);
        AssertSuccess(error, result);
    }

    [Fact]
    public void OrdinaryGitGuard_PreservesRawUnicodeAndEmptyValues()
    {
        var arguments = Enumerable.Range(0, 6).Select(RawValue).ToArray();
        var start = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(arguments));
        Assert.Equal(arguments, start.ArgumentList);
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardInput);
        Assert.True(start.RedirectStandardOutput);
        Assert.True(start.RedirectStandardError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProducerFailure_PropagatesBeforeChildOrCleanup(bool countFailure)
    {
        var failure = new InvalidOperationException("fixture producer failure");
        var source = new ObservedVector(Canary(IndexedToken).Arguments, Canary(EnumeratedToken).Arguments,
            producerFailure: failure, failCount: countFailure);
        var cleanupCalls = 0;
        CommandResult? result = null;
        using var cancellation = new CancellationTokenSource(Bound);
        var command = Command(Canary(IndexedToken).Arguments);
        var error = await Record.ExceptionAsync(async () => result = await Runner().RunAsync(
            new ProcessInvocation(Canary(IndexedToken).Executable, source, command.WorkingDirectory), command,
            _ => { cleanupCalls++; return Task.CompletedTask; }, cancellation.Token).WaitAsync(Bound));
        Observe("producer-failure", error, result, [source], cleanupCalls: cleanupCalls);
        Assert.Same(failure, error);
        Assert.Null(result);
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(0, source.EnumerationCalls);
    }

    [Fact]
    public void RawDisplay_MaximumEmptyVector_IsBoundedAndNotEnumerated()
    {
        var source = new ObservedVector(Enumerable.Repeat(string.Empty, CommandArgumentPolicy.MaximumArgumentCount).ToArray(),
            [EnumeratedToken], single: true, forbidEnumeration: true);
        string? formatted = null;
        var error = Record.Exception(() => formatted = CommandDisplay.FormatProcessArguments(source));
        Observe("maximum", error, null, [source], formatted: formatted);
        Assert.Null(error);
        Assert.Equal(string.Join(' ', Enumerable.Repeat("\"\"",
            CommandArgumentPolicy.MaximumArgumentCount)), formatted);
        AssertSingleObservation(source);
    }

    private async Task<(Exception? Error, CommandResult? Result)> Probe(
        IReadOnlyList<string> logical, IReadOnlyList<string> native, bool host = false)
    {
        var runner = Runner();
        var command = Command(logical);
        CommandResult? result = null;
        using var cancellation = new CancellationTokenSource(Bound);
        var error = await Record.ExceptionAsync(async () => result = await (host
            ? new HostCommandExecutionBackend(runner, new FixtureIdentity(Canary(IndexedToken).Executable))
                .ExecuteAsync(command, cancellation.Token)
            : runner.RunAsync(new ProcessInvocation(Canary(IndexedToken).Executable, native, command.WorkingDirectory),
                command, null, cancellation.Token)).WaitAsync(Bound));
        Observe(host ? "host" : "runner", error, result,
            ReferenceEquals(logical, native) ? [logical as ObservedVector] : [logical as ObservedVector, native as ObservedVector]);
        return (error, result);
    }

    private void Observe(string surface, Exception? error, CommandResult? result, ObservedVector?[] sources,
        string? formatted = null, string[]? copied = null, int? cleanupCalls = null) => output.WriteLine(JsonSerializer.Serialize(new
        {
            surface,
            exception = error?.GetType().FullName,
            parameter = (error as ArgumentException)?.ParamName,
            status = result?.Status.ToString(),
            exitCode = result?.ExitCode,
            stdout = result?.StandardOutput,
            stderr = result?.StandardError,
            arguments = result?.Arguments,
            sources = sources.Select(s => s is null ? null : new { s.CountReads, s.IndexReads, s.EnumerationCalls }),
            formatted,
            copied,
            cleanupCalls,
            writesFiles = false
        }));

    private static void AssertSuccess(Exception? error, CommandResult? result)
    {
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(IndexedToken, result.StandardOutput.TrimEnd('\r', '\n'));
        Assert.Equal(string.Empty, result.StandardError);
    }

    private static void AssertSingleObservation(ObservedVector source)
    {
        Assert.Equal(1, source.CountReads);
        Assert.All(source.IndexReads, reads => Assert.Equal(1, reads));
        Assert.Equal(0, source.EnumerationCalls);
    }

    private static ObservedVector NativeVector(int kind, bool single = false)
    {
        var alternate = Canary(kind == 1 ? EnumeratedToken + "\0ignored-suffix" : EnumeratedToken).Arguments;
        if (kind == 2) alternate = alternate.Concat(Enumerable.Repeat("pad", 257)).ToArray();
        return new ObservedVector(Canary(IndexedToken).Arguments, alternate, single: single);
    }

    private static ObservedVector? InvalidVector(int kind)
    {
        var safe = Canary(IndexedToken).Arguments;
        return kind switch
        {
            0 => null,
            1 => new(safe, safe, countOverride: -1),
            2 => new(safe, safe, countOverride: CommandArgumentPolicy.MaximumArgumentCount + 1),
            3 => new([null!], safe),
            4 => new([new string('a', CommandArgumentPolicy.MaximumArgumentCharacters + 1)], safe),
            5 => new(Enumerable.Repeat(new string('a', CommandArgumentPolicy.MaximumArgumentCharacters), 5).ToArray(), safe),
            6 => new(["private\0suffix"], safe),
            7 => new(["\uD800"], safe),
            8 => new(["\uDC00"], safe),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static string RawValue(int kind) => kind switch
    {
        0 => string.Empty,
        1 => "cafe\u0301",
        2 => "\u212B",
        3 => "\uD83D\uDE80",
        4 => "\u4E2D\u6587 \u53C2\u6570",
        5 => "line\r\nbreak\ttab",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ShellCommand Command(IReadOnlyList<string> arguments) =>
        new("git", arguments, Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(3));

    private static ProcessRunner Runner() => new(new AgentOptions(), TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), cleanupAdmission: new ProcessCleanupAdmissionGate(1));

    private static (string Executable, string[] Arguments) Canary(string value) => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), ["/d", "/c", "echo", value])
        : ("/bin/sh", ["-c", "printf '%s' \"$1\"", "canary", value]);

    // Exercise real dispatch, not executable supply-chain attestation.
    private sealed class FixtureIdentity(string executable) : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string logicalName) =>
            new(logicalName, executable, new string('a', 64), new string('b', 64), 1);
    }

    private sealed class ObservedVector(string[] indexed, string[] enumerated, bool single = false,
        int? countOverride = null, Exception? producerFailure = null, bool failCount = false,
        bool forbidEnumeration = false) : IReadOnlyList<string>
    {
        public int CountReads { get; private set; }
        public int[] IndexReads { get; } = new int[indexed.Length];
        public int EnumerationCalls { get; private set; }
        public int Count
        {
            get
            {
                CountReads++;
                if (producerFailure is not null && failCount) throw producerFailure;
                if (single && CountReads > 1) throw new InvalidOperationException("Count re-observed");
                return countOverride ?? indexed.Length;
            }
        }
        public string this[int index]
        {
            get
            {
                IndexReads[index]++;
                if (producerFailure is not null && !failCount) throw producerFailure;
                if (single && IndexReads[index] > 1) throw new InvalidOperationException("Index re-observed");
                return indexed[index];
            }
        }
        public IEnumerator<string> GetEnumerator()
        {
            EnumerationCalls++;
            if (forbidEnumeration) throw new InvalidOperationException("Caller enumeration forbidden");
            return ((IEnumerable<string>)enumerated).GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
