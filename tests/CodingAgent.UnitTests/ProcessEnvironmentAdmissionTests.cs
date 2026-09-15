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
public sealed class ProcessEnvironmentAdmissionTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    public static TheoryData<int, bool> InvalidMaps
    {
        get
        {
            var data = new TheoryData<int, bool>();
            for (var kind = 0; kind < 9; kind++)
            {
                data.Add(kind, false);
                data.Add(kind, true);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(InvalidMaps))]
    public void InvalidEntry_IsRejectedBeforeAnyEnvironmentMutation(int kind, bool clear)
    {
        var info = StartInfo();
        var before = Snapshot(info);
        var map = new ObservedMap(() => new[] { Pair("KEEP", "private-overwrite"), Invalid(kind) });
        var error = Record.Exception(() => ProcessEnvironmentPolicy.Apply(info, clear, map));
        var unchanged = before.SequenceEqual(Snapshot(info));
        output.WriteLine(JsonSerializer.Serialize(new { kind, clear, unchanged, error = error?.GetType().FullName }));
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal("environmentVariables", rejected.ParamName);
        Assert.DoesNotContain("private-", rejected.Message, StringComparison.Ordinal);
        Assert.True(unchanged);
        Assert.Equal(1, map.Enumerations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnumerationFailure_DoesNotPartiallyApplyOrClear(bool clear)
    {
        var info = StartInfo();
        var before = Snapshot(info);
        var map = new ObservedMap(Entries);
        Assert.Throws<InvalidOperationException>(() => ProcessEnvironmentPolicy.Apply(info, clear, map));
        Assert.Equal(before, Snapshot(info));
        Assert.Equal(1, map.Enumerations);

        static IEnumerable<KeyValuePair<string, string?>> Entries()
        {
            yield return Pair("KEEP", "private-partial-overwrite");
            throw new InvalidOperationException("private-enumeration-failure");
        }
    }

    [Fact]
    public void SourceAliasingDestination_IsCapturedBeforeClear_ExactlyOnce()
    {
        var info = StartInfo();
        var before = Snapshot(info);
        var map = new ObservedMap(() => info.Environment);
        ProcessEnvironmentPolicy.Apply(info, true, map);
        Assert.Equal(before, Snapshot(info));
        Assert.Equal(1, map.Enumerations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidOverrides_PreserveRawValuesNullDeletionAndClearSemantics(bool clear)
    {
        var info = StartInfo();
        const string raw = "value=unchanged\r\n\t\u0001e\u0301\U0001F600";
        var map = new ObservedMap(() => new[]
        {
            Pair("KEEP", "replaced"), Pair("REMOVE", null), Pair("EMPTY", ""),
            Pair(" N AME ", raw), Pair("\u540d\u79f0", "\u503c")
        });
        ProcessEnvironmentPolicy.Apply(info, clear, map);
        Assert.Equal("replaced", info.Environment["KEEP"]);
        Assert.False(info.Environment.ContainsKey("REMOVE"));
        Assert.Equal("", info.Environment["EMPTY"]);
        Assert.Equal(raw, info.Environment[" N AME "]);
        Assert.Equal("\u503c", info.Environment["\u540d\u79f0"]);
        Assert.Equal(!clear, info.Environment.ContainsKey("UNTOUCHED"));
        Assert.Equal(1, map.Enumerations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NullMap_RetainsExistingClearBehavior(bool clear)
    {
        var info = StartInfo();
        var before = Snapshot(info);
        ProcessEnvironmentPolicy.Apply(info, clear, null);
        if (clear)
            Assert.Empty(info.Environment);
        else
            Assert.Equal(before, Snapshot(info));
    }

    [Fact]
    public void NullDestination_FailsBeforeEnumeratingInput()
    {
        var map = new ObservedMap(() => throw new InvalidOperationException("must-not-enumerate"));
        var error = Assert.Throws<ArgumentNullException>(() => ProcessEnvironmentPolicy.Apply(null!, true, map));
        Assert.Equal("startInfo", error.ParamName);
        Assert.Equal(0, map.Enumerations);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task NativeDispatch_RejectsUnrepresentableEntryBeforeChildStart(int kind, bool host)
    {
        var map = new Dictionary<string, string?> { [NativeInvalid(kind).Key] = NativeInvalid(kind).Value };
        CommandResult? result = null;
        var error = await Record.ExceptionAsync(async () => result = await DispatchAsync(map, host).WaitAsync(Bound));
        WriteNative(kind, host, error, result);
        var rejected = Assert.IsType<ArgumentException>(error);
        Assert.Equal("environmentVariables", rejected.ParamName);
        Assert.DoesNotContain("CANARY", rejected.Message, StringComparison.Ordinal);
        Assert.Null(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeDispatch_ValidEntryStillReachesRealChild(bool host)
    {
        var result = await DispatchAsync(new Dictionary<string, string?>
        {
            ["AGENT_ENV_CANARY_VALUE"] = "native-ok"
        }, host).WaitAsync(Bound);
        WriteNative(-1, host, null, result);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("AGENT_ENV_CANARY_VALUE=native-ok", result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void GitGuardFactory_RejectsUnrepresentableEntry(int kind)
    {
        var entry = NativeInvalid(kind);
        var (executable, arguments) = Canary();
        var command = new ShellCommand(executable, arguments, Path.GetTempPath(), TimeSpan.FromSeconds(3),
            new Dictionary<string, string?> { [entry.Key] = entry.Value }, ClearInheritedEnvironment: true);
        var rejected = Assert.Throws<ArgumentException>(() => GitWorktreeCustodyLease.CreateGuardProcessStartInfo(command));
        Assert.Equal("environmentVariables", rejected.ParamName);
        Assert.DoesNotContain("CANARY", rejected.Message, StringComparison.Ordinal);
    }

    private static ProcessStartInfo StartInfo()
    {
        var info = new ProcessStartInfo();
        info.Environment.Clear();
        info.Environment["KEEP"] = "original";
        info.Environment["REMOVE"] = "original";
        info.Environment["UNTOUCHED"] = "original";
        return info;
    }

    private static string[] Snapshot(ProcessStartInfo info) => info.Environment
        .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => JsonSerializer.Serialize(pair)).ToArray();

    private static KeyValuePair<string, string?> Pair(string key, string? value) => new(key, value);

    private static KeyValuePair<string, string?> Invalid(int kind) => kind switch
    {
        0 => Pair(null!, "private-null-name"),
        1 => Pair("", "private-empty-name"),
        2 => Pair("private-name=alias", "value"),
        3 => Pair("private-name\0alias", "value"),
        4 => Pair("\0private-name", "value"),
        5 => Pair("VALUE", "private-value\0INJECTED=other"),
        6 => Pair("VALUE", "\0INJECTED=private-other"),
        7 => Pair("private-delete\0alias", null),
        8 => Pair("private-delete=alias", null),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static KeyValuePair<string, string?> NativeInvalid(int kind) => kind switch
    {
        0 => Pair("AGENT_ENV_CANARY_VALUE", "original\0AGENT_ENV_CANARY_INJECTED=appeared"),
        1 => Pair("AGENT_ENV_CANARY_VALUE=alias", "appeared"),
        2 => Pair("AGENT_ENV_CANARY_VALUE\0AGENT_ENV_CANARY_INJECTED", "appeared"),
        3 => Pair("AGENT_ENV_CANARY_VALUE", "\0AGENT_ENV_CANARY_INJECTED=appeared"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static async Task<CommandResult> DispatchAsync(IReadOnlyDictionary<string, string?> map, bool host)
    {
        var (executable, arguments) = Canary();
        var command = new ShellCommand("dotnet", arguments, Path.GetTempPath(), TimeSpan.FromSeconds(3),
            map, ClearInheritedEnvironment: true);
        var runner = new ProcessRunner(new AgentOptions(), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(2), cleanupAdmission: new ProcessCleanupAdmissionGate(1));
        using var cancellation = new CancellationTokenSource(Bound);
        return host
            ? await new HostCommandExecutionBackend(runner, new FixtureIdentity(executable)).ExecuteAsync(command, cancellation.Token)
            : await runner.RunAsync(new ProcessInvocation(executable, arguments, command.WorkingDirectory, map,
                ClearEnvironment: true), command, null, cancellation.Token);
    }

    private void WriteNative(int kind, bool host, Exception? error, CommandResult? result) => output.WriteLine(
        JsonSerializer.Serialize(new
        {
            kind, host, exception = error?.GetType().FullName, status = result?.Status.ToString(),
            exitCode = result?.ExitCode, stdout = result?.StandardOutput, stderr = result?.StandardError,
            writesFiles = false, modifiesParentEnvironment = false
        }));

    private static (string Executable, string[] Arguments) Canary() => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            ["/d", "/c", "set", "AGENT_ENV_CANARY"])
        : ("/bin/sh", ["-c", "printf 'AGENT_ENV_CANARY_VALUE=%s\\nAGENT_ENV_CANARY_INJECTED=%s\\n' \"${AGENT_ENV_CANARY_VALUE-unset}\" \"${AGENT_ENV_CANARY_INJECTED-unset}\""]);

    // Fixture only selects a real child; it does not attest executable supply-chain identity.
    private sealed class FixtureIdentity(string path) : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable) =>
            new(executable, path, new string('a', 64), new string('b', 64), 1);
    }

    // Supports aliasing and failing enumeration without changing process-wide environment.
    private sealed class ObservedMap(Func<IEnumerable<KeyValuePair<string, string?>>> entries)
        : IReadOnlyDictionary<string, string?>
    {
        public int Enumerations { get; private set; }
        public IEnumerator<KeyValuePair<string, string?>> GetEnumerator()
        {
            Enumerations++;
            if (Enumerations != 1)
                throw new InvalidOperationException("Environment input was enumerated more than once.");
            return entries().GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public int Count => throw new NotSupportedException();
        public IEnumerable<string> Keys => throw new NotSupportedException();
        public IEnumerable<string?> Values => throw new NotSupportedException();
        public string? this[string key] => throw new NotSupportedException();
        public bool ContainsKey(string key) => throw new NotSupportedException();
        public bool TryGetValue(string key, out string? value) => throw new NotSupportedException();
    }
}
