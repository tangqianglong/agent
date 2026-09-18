using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class ExecutionBackendTests
{
    private const string EvidenceOperationId = "11111111111111111111111111111111";

    public static IEnumerable<object[]> DockerEvidenceAdmission_Stages()
    {
        for (var stage = 0; stage < 8; stage++)
        foreach (var defect in new[] { "stderr", "whitespace", "nonzero", "missing-exit" })
            yield return [stage, defect];
    }

    public static IEnumerable<object[]> DockerEvidenceAdmission_EmptyQueries()
    {
        for (var stage = 0; stage < 6; stage++)
        foreach (var defect in new[] { "stderr", "whitespace", "nonzero", "missing-exit" })
            yield return [stage, defect];
    }

    [Theory]
    [MemberData(nameof(DockerEvidenceAdmission_Stages))]
    public async Task DockerEvidenceAdmission_ReconciliationRejectsUnreliableStage(int stage, string defect)
    {
        var options = DockerOptions();
        var evidence = DockerEvidence(options, EvidenceOperationId, "exited", false, 0);
        var results = EvidenceResults(evidence);
        TaintEvidence(results[stage], defect);
        var runner = new RecordingProcessRunner(results);
        var backend = CreateDockerBackend(options, runner);

        var result = await backend.ReconcileAsync(DurableCommand(EvidenceOperationId), $"command://{EvidenceOperationId}", CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, result.Status);
        Assert.Null(result.Result);
        Assert.Equal(stage + 1, runner.Invocations.Count);
        AssertNoDockerLogs(runner);
    }

    [Theory]
    [InlineData(0, "stderr")]
    [InlineData(0, "whitespace")]
    [InlineData(0, "nonzero")]
    [InlineData(0, "missing-exit")]
    [InlineData(1, "stderr")]
    [InlineData(1, "whitespace")]
    [InlineData(1, "nonzero")]
    [InlineData(1, "missing-exit")]
    public async Task DockerEvidenceAdmission_NoisyAbsenceIsUnavailable(int stage, string defect)
    {
        var results = new[] { Success(), Success() };
        TaintEvidence(results[stage], defect);
        var runner = new RecordingProcessRunner(results);
        var backend = CreateDockerBackend(DockerOptions(), runner);

        var result = await backend.ReconcileAsync(DurableCommand(EvidenceOperationId), $"command://{EvidenceOperationId}", CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, result.Status);
        Assert.Null(result.Result);
        Assert.Equal(stage + 1, runner.Invocations.Count);
    }

    [Theory]
    [MemberData(nameof(DockerEvidenceAdmission_EmptyQueries))]
    public async Task DockerEvidenceAdmission_CleanupRequiresReliableEmptyQueries(int stage, string defect)
    {
        var results = Enumerable.Range(0, 6).Select(_ => Success()).ToArray();
        TaintEvidence(results[stage], defect);
        var runner = new RecordingProcessRunner(results);
        var backend = CreateDockerBackend(DockerOptions(), runner);

        await Assert.ThrowsAsync<IOException>(() => backend.CleanupWorkspaceAsync(_root, CancellationToken.None));

        Assert.Equal(stage + 1, runner.Invocations.Count);
        Assert.DoesNotContain(runner.Invocations, invocation => DockerOperationArguments(invocation).Contains("rm"));
    }

    [Theory]
    [InlineData(false, "stderr")]
    [InlineData(false, "whitespace")]
    [InlineData(false, "nonzero")]
    [InlineData(false, "missing-exit")]
    [InlineData(true, "stderr")]
    [InlineData(true, "whitespace")]
    [InlineData(true, "nonzero")]
    [InlineData(true, "missing-exit")]
    public async Task DockerEvidenceAdmission_UnreliableRemoveNeedsIndependentAbsence(bool cache, string defect)
    {
        var results = cache
            ? new[] { Success(), Success(), Success(), Success(), Success(GetCacheVolume(_root)), Success(), Success(), Success() }
            : new[] { Success(new string('a', 64)), Success(), Success(), Success(), Success(), Success(), Success(), Success() };
        TaintEvidence(results[cache ? 5 : 1], defect);
        var runner = new RecordingProcessRunner(results);
        var backend = CreateDockerBackend(DockerOptions(), runner);

        await backend.CleanupWorkspaceAsync(_root, CancellationToken.None);

        Assert.Equal(8, runner.Invocations.Count);
        Assert.Single(runner.Invocations, invocation => DockerOperationArguments(invocation).Contains("rm"));
        Assert.All(runner.Invocations, AssertEvidenceInvocation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DockerEvidenceAdmission_FailedRemoveCannotRecoverFromNoisyAbsence(bool cache)
    {
        var results = cache
            ? new[] { Success(), Success(), Success(), Success(), Success(GetCacheVolume(_root)), Failure("remove failed"), Success() }
            : new[] { Success(new string('a', 64)), Failure("remove failed"), Success() };
        TaintEvidence(results[^1], "stderr");
        var runner = new RecordingProcessRunner(results);
        var backend = CreateDockerBackend(DockerOptions(), runner);

        await Assert.ThrowsAsync<IOException>(() => backend.CleanupWorkspaceAsync(_root, CancellationToken.None));

        Assert.Equal(results.Length, runner.Invocations.Count);
    }

    [Theory]
    [InlineData("stderr")]
    [InlineData("whitespace")]
    [InlineData("nonzero")]
    [InlineData("missing-exit")]
    public async Task DockerEvidenceAdmission_ResultVolumeCreationCannotDispatchOnUnreliableSuccess(string defect)
    {
        var options = DockerOptions();
        var evidence = DockerEvidence(options, EvidenceOperationId, "exited", false, 0);
        var create = Success(evidence.ResultVolume);
        TaintEvidence(create, defect);
        var runner = new RecordingProcessRunner(create, Success(evidence.ResultVolume), Success(evidence.ResultVolumeInspectJson));
        var backend = CreateDockerBackend(options, runner);

        await Assert.ThrowsAsync<IOException>(() => backend.ExecuteAsync(DurableCommand(EvidenceOperationId), CancellationToken.None));

        Assert.Single(runner.Invocations);
        Assert.Equal("create", DockerOperationArguments(runner.Invocations[0])[1]);
    }

    [Theory]
    [InlineData("stderr")]
    [InlineData("whitespace")]
    [InlineData("nonzero")]
    [InlineData("missing-exit")]
    public async Task DockerEvidenceAdmission_DaemonProbeRejectsUnreliableSuccess(string defect)
    {
        var response = Success("""{"ID":"expected-daemon","MemoryLimit":true,"SwapLimit":true,"CpuCfsPeriod":true,"CpuCfsQuota":true,"PidsLimit":true}""");
        TaintEvidence(response, defect);
        var runner = new RecordingProcessRunner(response);

        var result = await EvidenceProbe(runner).ProbeAsync();

        Assert.Equal(DockerDaemonProbeStatus.Unavailable, result.Status);
        Assert.Single(runner.Invocations);
    }

    [Theory]
    [InlineData(CommandExecutionStatus.Failed, DockerDaemonProbeStatus.Unavailable)]
    [InlineData(CommandExecutionStatus.Cancelled, DockerDaemonProbeStatus.Unavailable)]
    [InlineData(CommandExecutionStatus.Rejected, DockerDaemonProbeStatus.Unavailable)]
    [InlineData(CommandExecutionStatus.TimedOut, DockerDaemonProbeStatus.TimedOut)]
    public async Task DockerEvidenceAdmission_DaemonProbePreservesNonSuccessMapping(CommandExecutionStatus status, DockerDaemonProbeStatus expected)
    {
        var response = Success("""{"ID":"expected-daemon","MemoryLimit":true,"SwapLimit":true,"CpuCfsPeriod":true,"CpuCfsQuota":true,"PidsLimit":true}""");
        response.Status = status;
        var runner = new RecordingProcessRunner(response);
        Assert.Equal(expected, (await EvidenceProbe(runner).ProbeAsync()).Status);
    }

    [Fact]
    public async Task DockerEvidenceAdmission_CleanReceiptPreservesLogicalDiagnostics()
    {
        var options = DockerOptions();
        var evidence = DockerEvidence(options, EvidenceOperationId, "exited", false, 0,
            standardOutput: "verified output \uFFFD", standardError: "logical command warning");
        var runner = new RecordingProcessRunner(EvidenceResults(evidence));
        var backend = CreateDockerBackend(options, runner);

        var result = await backend.ReconcileAsync(DurableCommand(EvidenceOperationId), $"command://{EvidenceOperationId}", CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Completed, result.Status);
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Result!.Status);
        Assert.Equal(evidence.StandardOutput, result.Result.StandardOutput);
        Assert.Equal(evidence.StandardError, result.Result.StandardError);
        Assert.Equal(8, runner.Invocations.Count);
        Assert.All(runner.Invocations, AssertEvidenceInvocation);
    }

    [Fact]
    public async Task DockerEvidenceAdmission_CleanAbsenceAndProbeStillWork()
    {
        var runner = new RecordingProcessRunner(Success(), Success());
        var backend = CreateDockerBackend(DockerOptions(), runner);
        var result = await backend.ReconcileAsync(DurableCommand(EvidenceOperationId), $"command://{EvidenceOperationId}", CancellationToken.None);
        Assert.Equal(CommandDispatchReconciliationStatus.NotFound, result.Status);
        Assert.Equal(2, runner.Invocations.Count);
        Assert.All(runner.Invocations, AssertEvidenceInvocation);

        var probeRunner = new RecordingProcessRunner(Success("""{"ID":"expected-daemon","MemoryLimit":true,"SwapLimit":true,"CpuCfsPeriod":true,"CpuCfsQuota":true,"PidsLimit":true}"""));
        Assert.Equal(DockerDaemonProbeStatus.Unverified, (await EvidenceProbe(probeRunner).ProbeAsync()).Status);
        AssertEvidenceInvocation(Assert.Single(probeRunner.Invocations));
    }

    [Fact]
    public async Task DockerEvidenceAdmission_OrdinaryCommandDoesNotAcquireEvidencePolicy()
    {
        var response = Success("ordinary output");
        response.StandardError = "ordinary warning";
        var runner = new RecordingProcessRunner(response);
        var backend = CreateDockerBackend(DockerOptions(), runner);

        var result = await backend.ExecuteAsync(new ShellCommand("dotnet", ["--info"], _root), CancellationToken.None);

        Assert.Same(response, result);
        var invocation = Assert.Single(runner.Invocations);
        Assert.False(invocation.RequireCompleteOutput);
        Assert.False(invocation.RequireUtf8Output);
    }

    public static IEnumerable<object[]> DockerEvidenceAdmission_ByteCases()
    {
        foreach (var context in new[] { "probe", "lookup", "manifest", "stdout-reader", "stderr-reader" })
        foreach (var stream in new[] { "stdout", "stderr" })
        foreach (var defect in new[] { "invalid-utf8", "utf16-bom", "overflow" })
            yield return [context, stream, defect];
    }

    [Theory]
    [MemberData(nameof(DockerEvidenceAdmission_ByteCases))]
    public async Task DockerEvidenceAdmission_RealProcessRejectsLossyOrTruncatedEvidence(string context, string stream, string defect)
    {
        var options = DockerOptions();
        var evidence = DockerEvidence(options, EvidenceOperationId, "exited", false, 0);
        var target = context switch { "manifest" => 5, "stdout-reader" => 6, "stderr-reader" => 7, _ => 0 };
        byte[] bytes = defect switch
        {
            "invalid-utf8" => [0x61, 0xFF, 0x62],
            "utf16-bom" => [0xFF, 0xFE, 0x61, 0x00],
            _ => Encoding.UTF8.GetBytes(new string('a', 129))
        };
        var runner = new EvidenceByteRunner(EvidenceResults(evidence), target, bytes, stream);
        if (context == "probe")
            Assert.Equal(DockerDaemonProbeStatus.Unavailable, (await EvidenceProbe(runner).ProbeAsync()).Status);
        else
        {
            var backend = CreateDockerBackend(options, runner);
            var result = await backend.ReconcileAsync(DurableCommand(EvidenceOperationId), $"command://{EvidenceOperationId}", CancellationToken.None);
            Assert.Equal(CommandDispatchReconciliationStatus.Unavailable, result.Status);
            Assert.Null(result.Result);
        }
        Assert.Equal(target + 1, runner.Calls);
        Assert.NotNull(runner.Actual);
        Assert.Equal(CommandExecutionStatus.Failed, runner.Actual.Status);
        Assert.Null(runner.Actual.ExitCode);
        Assert.Empty(runner.Actual.StandardOutput);
        Assert.Contains("输出读取失败", runner.Actual.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ascii")]
    [InlineData("unicode")]
    [InlineData("empty")]
    public async Task DockerEvidenceAdmission_RealReaderAcceptsCompleteBoundaryAndValidUtf8(string kind)
    {
        var text = kind switch { "ascii" => new string('x', 128), "unicode" => new string('x', 124) + "\U0001F9EA\uFFFDx", _ => "" };
        var options = DockerOptions();
        var evidence = DockerEvidence(options, EvidenceOperationId, "exited", false, 0, standardOutput: text);
        var runner = new EvidenceByteRunner(EvidenceResults(evidence), 6, Encoding.UTF8.GetBytes(text), "stdout");
        var backend = CreateDockerBackend(options, runner);

        var result = await backend.ReconcileAsync(DurableCommand(EvidenceOperationId), $"command://{EvidenceOperationId}", CancellationToken.None);

        Assert.Equal(CommandDispatchReconciliationStatus.Completed, result.Status);
        Assert.Equal(text, result.Result!.StandardOutput);
        Assert.Equal(CommandExecutionStatus.Succeeded, runner.Actual!.Status);
        Assert.Equal(text, runner.Actual.StandardOutput);
        Assert.Equal(8, runner.Calls);
    }

    private DockerDaemonProbe EvidenceProbe(IProcessRunner runner)
    {
        var options = DockerOptions();
        return new DockerDaemonProbe(options, runner,
            new FixedDockerExecutableIdentityProvider(DockerExecutableIdentityTestFixture.Create(options.DockerExecutable)),
            new FixedDockerClientTlsMaterialIdentityProvider(options));
    }

    private static void AssertEvidenceInvocation(ProcessInvocation invocation)
    {
        Assert.True(invocation.RequireCompleteOutput);
        Assert.True(invocation.RequireUtf8Output);
    }

    private static CommandResult[] EvidenceResults(DockerEvidenceSnapshot evidence) =>
    [
        Success(evidence.ListOutput), Success(evidence.InspectJson), Success(evidence.ImageEnvironmentJson),
        Success(evidence.ResultVolume), Success(evidence.ResultVolumeInspectJson), Success(evidence.ManifestJson),
        Success(evidence.StandardOutput), Success(evidence.StandardError)
    ];

    private static void TaintEvidence(CommandResult result, string defect)
    {
        switch (defect)
        {
            case "stderr": result.StandardError = "daemon warning"; break;
            case "whitespace": result.StandardError = " \r\n\t"; break;
            case "nonzero": result.ExitCode = 17; break;
            case "missing-exit": result.ExitCode = null; break;
            default: throw new ArgumentException("Unknown test defect.", nameof(defect));
        }
    }

    // The real child writes raw bytes without any Docker or network operation. Only the fixture
    // launch parameters change; all evidence admission flags survive the with-expression.
    private sealed class EvidenceByteRunner(CommandResult[] results, int target, byte[] bytes, string stream) : IProcessRunner
    {
        public int Calls { get; private set; }
        public CommandResult? Actual { get; private set; }

        public async Task<CommandResult> RunAsync(ProcessInvocation invocation, ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup, CancellationToken cancellationToken)
        {
            var index = Calls++;
            if (index != target) return results[index];
            Assert.Null(cleanup);
            ProcessInvocation producer;
            if (OperatingSystem.IsWindows())
            {
                var script = "$s=[Console]::OpenStandard" + (stream == "stdout" ? "Output" : "Error") + "();" +
                    $"$b=[Convert]::FromBase64String('{Convert.ToBase64String(bytes)}');$s.Write($b,0,$b.Length);$s.Flush();exit 0";
                producer = invocation with { FileName = "powershell.exe", Arguments = ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script], ClearEnvironment = false, EnvironmentVariables = null };
            }
            else
            {
                var octal = string.Concat(bytes.Select(b => "\\" + Convert.ToString(b, 8).PadLeft(3, '0')));
                producer = invocation with { FileName = "/bin/sh", Arguments = ["-c", $"printf '{octal}'" + (stream == "stderr" ? " >&2" : "") + "; exit 0"], ClearEnvironment = false, EnvironmentVariables = null };
            }
            var process = new ProcessRunner(new AgentOptions { MaxCommandOutputLength = 128, CommandTimeoutSeconds = 15 });
            Actual = await process.RunAsync(producer, logicalCommand with { Timeout = TimeSpan.FromSeconds(15) }, null, cancellationToken);
            return Actual;
        }
    }
}
