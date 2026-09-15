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
public sealed class ProcessEnvironmentBoundsTests(ITestOutputHelper output)
{
    private const int EntryLimit = 128;
    private const int NameLimit = 256;
    private const int ValueLimit = 65_536;
    private const int CharacterBudget = 131_072;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    public static TheoryData<int, bool> SizeCases => new()
    {
        { 0, false }, { 0, true }, { 1, false }, { 1, true },
        { 2, false }, { 2, true }, { 3, false }, { 3, true }
    };

    [Theory]
    [MemberData(nameof(SizeCases))]
    public void OverLimit_RejectsBeforeDestinationMutation(int kind, bool clear)
    {
        var info = Destination();
        var before = Snapshot(info);
        var map = Map(Entries(kind, excessive: true));
        var error = Record.Exception(() => ProcessEnvironmentPolicy.Apply(info, clear, map));
        var unchanged = before.SequenceEqual(Snapshot(info));
        Observe("over-limit", map, error, unchanged: unchanged);
        Rejected(error);
        Assert.True(unchanged);
        SingleSource(map);
        Assert.True(map.CurrentReads <= EntryLimit);
        Assert.True(map.MoveNextCalls <= EntryLimit + 1);
    }

    [Theory]
    [MemberData(nameof(SizeCases))]
    public void ExactBoundary_PreservesRawEntriesAndClearSemantics(int kind, bool clear)
    {
        var info = Destination();
        var entries = Entries(kind, excessive: false);
        var map = Map(entries);
        var error = Record.Exception(() => ProcessEnvironmentPolicy.Apply(info, clear, map));
        Observe("exact-boundary", map, error);
        Assert.Null(error);
        foreach (var entry in entries) Assert.Equal(entry.Value, info.Environment[entry.Key]);
        Assert.Equal(!clear, info.Environment.ContainsKey("UNTOUCHED"));
        SingleSource(map);
        Assert.Equal(entries.Length, map.CurrentReads);
        Assert.Equal(entries.Length + 1, map.MoveNextCalls);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(int.MaxValue, false)]
    [InlineData(int.MaxValue, true)]
    public void MisleadingCount_IsNeverReadAndDoesNotChangeValidEnumeration(int declaredCount, bool clear)
    {
        var info = Destination();
        KeyValuePair<string, string?>[] entries = [Pair("KEEP", "changed"), Pair("REMOVE", null)];
        var map = Map(entries, declaredCount);
        var error = Record.Exception(() => ProcessEnvironmentPolicy.Apply(info, clear, map));
        Observe("count-independent", map, error);
        Assert.Null(error);
        Assert.Equal("changed", info.Environment["KEEP"]);
        Assert.False(info.Environment.ContainsKey("REMOVE"));
        Assert.Equal(!clear, info.Environment.ContainsKey("UNTOUCHED"));
        SingleSource(map);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnboundedProducer_StopsBeforeOverflowCurrentOrFurtherMoveNext(bool poisonCurrent, bool clear)
    {
        var info = Destination();
        var before = Snapshot(info);
        // A deterministic poison bounds pristine execution; never run an actual endless producer.
        var map = new ObservedMap(() => Repeated().GetEnumerator(), poison: true, poisonCurrent: poisonCurrent);
        var error = Record.Exception(() => ProcessEnvironmentPolicy.Apply(info, clear, map));
        var unchanged = before.SequenceEqual(Snapshot(info));
        Observe("bounded-producer", map, error, unchanged: unchanged);
        Rejected(error);
        Assert.True(unchanged);
        SingleSource(map);
        Assert.Equal(EntryLimit + 1, map.MoveNextCalls);
        Assert.Equal(EntryLimit, map.CurrentReads);

        static IEnumerable<KeyValuePair<string, string?>> Repeated()
        {
            while (true) yield return Pair("KEEP", "private-repeat");
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NativeOverCount_RejectsBeforeControlledChildLaunch(bool host, bool clear)
    {
        var map = Map(NativeEntries(EntryLimit + 1));
        var (error, result, cleanupCalls, slots) = await Dispatch(map, host, clear);
        Observe("native-over-count", map, error, result, cleanupCalls: cleanupCalls, availableSlots: slots);
        Rejected(error);
        Assert.Null(result);
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(1, slots);
        SingleSource(map);
        Assert.Equal(EntryLimit, map.CurrentReads);
        Assert.Equal(EntryLimit + 1, map.MoveNextCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NativeExactCount_PreservesRealDispatchAndOutput(bool host, bool clear)
    {
        var map = Map(NativeEntries(EntryLimit));
        var (error, result, cleanupCalls, slots) = await Dispatch(map, host, clear);
        Observe("native-valid", map, error, result, cleanupCalls: cleanupCalls, availableSlots: slots);
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ENV-BOUND-CANARY\nhit\n", result.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal(0, cleanupCalls);
        Assert.Equal(1, slots);
        SingleSource(map);
        Assert.Equal(EntryLimit, map.CurrentReads);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void GitFactory_RejectsOverLimitWithoutLaunch(int kind)
    {
        var map = Map(Entries(kind, excessive: true));
        ProcessStartInfo? info = null;
        var error = Record.Exception(() => info = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(map, true)));
        Observe("git-over-limit", map, error);
        Rejected(error);
        Assert.Null(info);
        SingleSource(map);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void GitFactory_PreservesExactBoundariesWithoutLaunch(int kind)
    {
        var entries = Entries(kind, excessive: false);
        var map = Map(entries);
        ProcessStartInfo? info = null;
        var error = Record.Exception(() => info = GitWorktreeCustodyLease.CreateGuardProcessStartInfo(Command(map, true)));
        Observe("git-exact-boundary", map, error);
        Assert.Null(error);
        Assert.NotNull(info);
        Assert.Equal(entries.Length, info.Environment.Count);
        foreach (var entry in entries) Assert.Equal(entry.Value, info.Environment[entry.Key]);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.True(info.RedirectStandardInput);
        Assert.True(info.RedirectStandardOutput);
        Assert.True(info.RedirectStandardError);
        SingleSource(map);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AliasedDestination_IsCapturedBeforeClearOrOversizeRejection(bool excessive)
    {
        var info = new ProcessStartInfo();
        info.Environment.Clear();
        foreach (var entry in NativeEntries(EntryLimit + (excessive ? 1 : 0)))
            info.Environment[entry.Key] = entry.Value;
        var before = Snapshot(info);
        var map = new ObservedMap(() => info.Environment.GetEnumerator());
        var error = Record.Exception(() => ProcessEnvironmentPolicy.Apply(info, true, map));
        var unchanged = before.SequenceEqual(Snapshot(info));
        Observe("alias", map, error, unchanged: unchanged);
        if (excessive) Rejected(error);
        else Assert.Null(error);
        Assert.True(unchanged);
        SingleSource(map);
    }

    private async Task<(Exception? Error, CommandResult? Result, int CleanupCalls, int Slots)> Dispatch(
        ObservedMap map, bool host, bool clear)
    {
        var (file, args) = Canary();
        var command = new ShellCommand("dotnet", args, Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(3),
            map, ClearInheritedEnvironment: clear);
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = new ProcessRunner(new AgentOptions(), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(2), cleanupAdmission: gate);
        var cleanupCalls = 0;
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await (host
            ? new HostCommandExecutionBackend(runner, new FixtureIdentity(file)).ExecuteAsync(command, CancellationToken.None)
            : runner.RunAsync(new ProcessInvocation(file, args, command.WorkingDirectory, map, clear), command,
                _ => { cleanupCalls++; return Task.CompletedTask; }, CancellationToken.None)).WaitAsync(Bound));
        return (error, result, cleanupCalls, gate.AvailableSlots);
    }

    private void Observe(string boundary, ObservedMap map, Exception? error, CommandResult? result = null,
        bool? unchanged = null, int cleanupCalls = 0, int? availableSlots = null) =>
        output.WriteLine(JsonSerializer.Serialize(new
        {
            boundary, exception = error?.GetType().FullName, parameter = (error as ArgumentException)?.ParamName,
            status = result?.Status.ToString(), exitCode = result?.ExitCode,
            stdout = result?.StandardOutput, stderr = result?.StandardError, unchanged, cleanupCalls, availableSlots,
            map.Enumerations, map.CountReads, map.OtherAccesses, map.MoveNextCalls, map.CurrentReads, map.DisposeCalls,
            writesFiles = false
        }));

    private static void SingleSource(ObservedMap map)
    {
        Assert.Equal(1, map.Enumerations);
        Assert.Equal(0, map.CountReads);
        Assert.Equal(0, map.OtherAccesses);
        Assert.Equal(1, map.DisposeCalls);
    }

    private static void Rejected(Exception? error)
    {
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal("environmentVariables", rejected.ParamName);
        Assert.DoesNotContain("private-", rejected.Message, StringComparison.Ordinal);
    }

    private static ProcessStartInfo Destination()
    {
        var info = new ProcessStartInfo();
        info.Environment.Clear();
        info.Environment["KEEP"] = "original";
        info.Environment["REMOVE"] = "original";
        info.Environment["UNTOUCHED"] = "original";
        return info;
    }

    private static KeyValuePair<string, string?>[] Snapshot(ProcessStartInfo info) =>
        info.Environment.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();

    private static KeyValuePair<string, string?>[] Entries(int kind, bool excessive) => kind switch
    {
        0 => NativeEntries(EntryLimit + (excessive ? 1 : 0)),
        1 => [Pair("KEEP", "changed"), Pair(new string('N', NameLimit + (excessive ? 1 : 0)), "v")],
        2 => [Pair("KEEP", "changed"), Pair("LONG", new string('v', ValueLimit + (excessive ? 1 : 0)))],
        // Count UTF-16 code units, not UTF-8/JSON bytes; both values stay within the per-value limit.
        _ => [Pair("KEEP", new string('v', ValueLimit)), Pair("B",
            new string('\u4E2D', CharacterBudget - (4 + ValueLimit + 2) - 3 + (excessive ? 1 : 0)))]
    };

    private static KeyValuePair<string, string?>[] NativeEntries(int count) => Enumerable.Range(0, count)
        .Select(i => i == 0 ? Pair("AGENT_TEST_R700_VALUE", "hit") : Pair("AGENT_BND_" + i, "v")).ToArray();

    private static KeyValuePair<string, string?> Pair(string name, string? value) => new(name, value);

    private static ObservedMap Map(KeyValuePair<string, string?>[] entries, int? declaredCount = null) =>
        new(() => ((IEnumerable<KeyValuePair<string, string?>>)entries).GetEnumerator(), declaredCount);

    private static ShellCommand Command(ObservedMap map, bool clear)
    {
        var (file, args) = Canary();
        return new ShellCommand(file, args, Directory.GetCurrentDirectory(), TimeSpan.FromSeconds(3), map,
            ClearInheritedEnvironment: clear);
    }

    private static (string File, string[] Args) Canary() => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            ["/d", "/c", "echo ENV-BOUND-CANARY&echo %AGENT_TEST_R700_VALUE%"])
        : ("/bin/sh", ["-c", "printf 'ENV-BOUND-CANARY\\n%s\\n' \"$AGENT_TEST_R700_VALUE\""]);

    // Real fixture dispatch only, not executable supply-chain attestation.
    private sealed class FixtureIdentity(string path) : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string logicalName) =>
            new(logicalName, path, new string('a', 64), new string('b', 64), 1);
    }

    private sealed class ObservedMap(Func<IEnumerator<KeyValuePair<string, string?>>> factory,
        int? declaredCount = null, bool poison = false, bool poisonCurrent = false)
        : IReadOnlyDictionary<string, string?>
    {
        public int Enumerations { get; private set; }
        public int CountReads { get; private set; }
        public int OtherAccesses { get; private set; }
        public int MoveNextCalls { get; private set; }
        public int CurrentReads { get; private set; }
        public int DisposeCalls { get; private set; }
        public int Count { get { CountReads++; return declaredCount ?? throw new NotSupportedException(); } }
        public IEnumerable<string> Keys => throw Unexpected();
        public IEnumerable<string?> Values => throw Unexpected();
        public string? this[string key] => throw Unexpected();
        public bool ContainsKey(string key) => throw Unexpected();
        public bool TryGetValue(string key, out string? value) => throw Unexpected();
        private NotSupportedException Unexpected() { OtherAccesses++; return new(); }
        public IEnumerator<KeyValuePair<string, string?>> GetEnumerator()
        {
            Enumerations++;
            if (Enumerations != 1) throw new InvalidOperationException("private-second-enumeration");
            return new Observer(this, factory());
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private sealed class Observer(ObservedMap owner, IEnumerator<KeyValuePair<string, string?>> inner)
            : IEnumerator<KeyValuePair<string, string?>>
        {
            public KeyValuePair<string, string?> Current
            {
                get
                {
                    owner.CurrentReads++;
                    if (owner.IsPoisonCurrent && owner.CurrentReads == EntryLimit + 1)
                        throw new InvalidOperationException("private-overflow-current");
                    return inner.Current;
                }
            }
            object IEnumerator.Current => Current;
            public bool MoveNext()
            {
                owner.MoveNextCalls++;
                if (owner.IsPoison && owner.MoveNextCalls == EntryLimit + 2)
                    throw new InvalidOperationException("private-overflow-movenext");
                return inner.MoveNext();
            }
            public void Reset() => throw new NotSupportedException();
            public void Dispose() { owner.DisposeCalls++; inner.Dispose(); }
        }
        private bool IsPoison => poison;
        private bool IsPoisonCurrent => poisonCurrent;
    }
}
