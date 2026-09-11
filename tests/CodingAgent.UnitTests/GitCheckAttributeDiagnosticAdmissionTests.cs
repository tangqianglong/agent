using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class GitCheckAttributeDiagnosticAdmissionTests(ITestOutputHelper output)
{
    private const string Probe = "round620-probe.cs";
    private const string Driver = "round620-denied-driver";
    private const string Proof = "round620-proof";
    private static readonly string[] Operations = ["commit", "leased", "object"];

    public static TheoryData<string, string> InvalidEvidence => Cases(
        "exit-null", "exit-negative", "exit-one", "exit-two", "exit-128",
        "stderr-warning", "stderr-error", "stderr-space", "stderr-newline", "stderr-truncation", "stderr-null",
        "stdout-null");
    public static TheoryData<string, string> SafeEvidence => Cases("unspecified", "unset");
    public static TheoryData<string, string> NativeControls => Cases("unspecified", "unset", "driver");
    public static TheoryData<string, int> UnsuccessfulEvidence
    {
        get
        {
            var cases = new TheoryData<string, int>();
            foreach (var operation in Operations)
            foreach (var status in Enum.GetValues<CommandExecutionStatus>().Where(s => s != CommandExecutionStatus.Succeeded)
                         .Select(s => (int)s).Append(123))
                cases.Add(operation, status);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(InvalidEvidence))]
    public async Task GitCheckAttributeDiagnostic_IncompleteEvidenceCannotAuthorizeMutation(string operation, string kind)
    {
        var shell = new RecordingShell(Invalid(kind));

        var status = await InvokeAsync(shell, operation);

        Assert.Equal(CommandExecutionStatus.Rejected, status);
        Assert.Equal(0, shell.MutationRequests);
        Assert.Single(shell.Commands);
    }

    [Theory]
    [MemberData(nameof(SafeEvidence))]
    public async Task GitCheckAttributeDiagnostic_CompleteDiagnosticFreeEvidenceReachesBlockedMutation(
        string operation, string value)
    {
        var shell = new RecordingShell(Success(Complete(value)));

        var status = await InvokeAsync(shell, operation);

        Assert.Equal(CommandExecutionStatus.Failed, status);
        Assert.Equal(1, shell.MutationRequests);
        Assert.Equal(operation == "object" ? "read-tree" : "add", shell.Commands[^1].Arguments[0]);
    }

    [Theory]
    [MemberData(nameof(UnsuccessfulEvidence))]
    public async Task GitCheckAttributeDiagnostic_UnsuccessfulStatusCannotAuthorizeMutation(string operation, int status)
    {
        var shell = new RecordingShell(new CommandResult
        {
            Status = (CommandExecutionStatus)status, ExitCode = 0, StandardOutput = Complete()
        });

        var observed = await InvokeAsync(shell, operation);

        Assert.NotEqual(CommandExecutionStatus.Succeeded, observed);
        Assert.Equal(0, shell.MutationRequests);
        Assert.Single(shell.Commands);
    }

    [WindowsFact]
    public Task GitCheckAttributeDiagnostic_NativeUnreadableCommitFilterCannotAuthorizeMutation() =>
        NativeUnreadableAsync("commit", "filter");

    [WindowsFact]
    public Task GitCheckAttributeDiagnostic_NativeUnreadableCommitMergeCannotAuthorizeMutation() =>
        NativeUnreadableAsync("commit", "merge");

    [WindowsFact]
    public Task GitCheckAttributeDiagnostic_NativeUnreadableLeasedFilterCannotAuthorizeMutation() =>
        NativeUnreadableAsync("leased", "filter");

    [WindowsFact]
    public Task GitCheckAttributeDiagnostic_NativeUnreadableLeasedMergeCannotAuthorizeMutation() =>
        NativeUnreadableAsync("leased", "merge");

    [WindowsFact]
    public Task GitCheckAttributeDiagnostic_NativeUnreadableObjectFilterCannotAuthorizeMutation() =>
        NativeUnreadableAsync("object", "filter");

    [WindowsFact]
    public Task GitCheckAttributeDiagnostic_NativeUnreadableObjectMergeCannotAuthorizeMutation() =>
        NativeUnreadableAsync("object", "merge");

    private async Task NativeUnreadableAsync(string operation, string attribute)
    {
        using var shell = new NativeShell($"{Probe} {attribute}={Driver} {Proof}\n");
        var readable = await shell.InspectAsync(includeProof: true);
        AssertCompleteNative(readable);
        Assert.Contains(Triple(attribute, Driver), readable.StandardOutput, StringComparison.Ordinal);
        Assert.Contains(Triple(Proof, "set"), readable.StandardOutput, StringComparison.Ordinal);

        CommandExecutionStatus observed;
        using (var locked = new FileStream(shell.AttributeFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var unreadable = await shell.InspectAsync(includeProof: true);
            Assert.Equal(CommandExecutionStatus.Succeeded, unreadable.Status);
            Assert.Equal(0, unreadable.ExitCode);
            Assert.Equal(Complete() + Triple(Proof, "unspecified"), unreadable.StandardOutput);
            Assert.False(string.IsNullOrWhiteSpace(unreadable.StandardError));
            observed = await InvokeAsync(shell, operation);
            var publicResult = Assert.IsType<CommandResult>(shell.PublicResult);
            Assert.Equal(CommandExecutionStatus.Succeeded, publicResult.Status);
            Assert.Equal(0, publicResult.ExitCode);
            Assert.Equal(Complete(), publicResult.StandardOutput);
            Assert.False(string.IsNullOrWhiteSpace(publicResult.StandardError));
        }

        // Recovery proves the missing attributes were a read failure, not absence.
        var recovered = await shell.InspectAsync(includeProof: true);
        AssertCompleteNative(recovered);
        Assert.Equal(readable.StandardOutput, recovered.StandardOutput);
        output.WriteLine($"Native read-failure preconditions passed: {operation}; {attribute}; success/exit0/unspecified/stderr; recovery confirmed.");
        Assert.Equal(CommandExecutionStatus.Rejected, observed);
        Assert.Equal(0, shell.MutationRequests);
        Assert.Single(shell.Commands);
    }

    [Theory]
    [MemberData(nameof(NativeControls))]
    public async Task GitCheckAttributeDiagnostic_NativeReadableControlsKeepAdmissionBoundary(
        string operation, string rule)
    {
        var attributes = rule switch
        {
            "unset" => "-filter -merge", "driver" => $"filter={Driver}", _ => "text"
        };
        using var shell = new NativeShell($"{Probe} {attributes} {Proof}\n");
        var native = await shell.InspectAsync(includeProof: true);
        AssertCompleteNative(native);
        Assert.Contains(Triple(Proof, "set"), native.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(rule switch
        {
            "unset" => Complete("unset"), "driver" => Triple("filter", Driver) + Triple("merge", "unspecified"),
            _ => Complete()
        } + Triple(Proof, "set"), native.StandardOutput);
        output.WriteLine($"Native readable control preconditions passed: {operation}; {rule}.");

        var observed = await InvokeAsync(shell, operation);

        Assert.Equal(rule == "driver" ? CommandExecutionStatus.Rejected : CommandExecutionStatus.Failed, observed);
        Assert.Equal(rule == "driver" ? 0 : 1, shell.MutationRequests);
    }

    private static void AssertCompleteNative(CommandResult result)
    {
        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardError);
    }

    private static TheoryData<string, string> Cases(params string[] variants)
    {
        var cases = new TheoryData<string, string>();
        foreach (var operation in Operations)
        foreach (var variant in variants) cases.Add(operation, variant);
        return cases;
    }

    private static string Triple(string attribute, string value) => $"{Probe}\0{attribute}\0{value}\0";
    private static string Complete(string value = "unspecified") => Triple("filter", value) + Triple("merge", value);
    private static CommandResult Success(string text) => new()
    {
        Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = text
    };
    private static CommandResult Invalid(string kind) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        ExitCode = kind switch
        {
            "exit-null" => null, "exit-negative" => -1, "exit-one" => 1, "exit-two" => 2, "exit-128" => 128, _ => 0
        },
        StandardOutput = kind == "stdout-null" ? null! : Complete(),
        StandardError = kind switch
        {
            "stderr-warning" => "warning: unable to access attributes: Permission denied\n",
            "stderr-error" => "error: attributes unavailable\n", "stderr-space" => " ", "stderr-newline" => "\n",
            "stderr-truncation" => "\n...[truncated]...\n", "stderr-null" => null!, _ => string.Empty
        }
    };

    private static async Task<CommandExecutionStatus> InvokeAsync(RecordingShell shell, string operation)
    {
        var tool = new GitTool(shell);
        await using var lease = new ActiveLease();
        return operation switch
        {
            "commit" => (await tool.CommitAsync(shell.Repository, "fixture only", [Probe], CancellationToken.None)).Status,
            "leased" => (await tool.CommitAsync(shell.Repository, "fixture only", [Probe], lease, CancellationToken.None)).Status,
            "object" => (await tool.CreateCommitObjectAsync(shell.Repository, "fixture only", [Probe],
                new string('a', 40), lease, CancellationToken.None)).Status,
            _ => throw new ArgumentException("Unknown operation.", nameof(operation))
        };
    }

    private sealed class ActiveLease : IProjectLockLease
    {
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private class RecordingShell(CommandResult result) : IShellTool
    {
        public string Repository { get; } = RepositoryTestPaths.FindRepositoryRoot();
        public List<ShellCommand> Commands { get; } = [];
        public int MutationRequests { get; private set; }
        public CommandResult? PublicResult { get; private set; }
        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            Commands.Add(command);
            if (command.Arguments[0] == "check-attr")
            {
                Assert.Equal(new[] { "check-attr", "-z", "filter", "merge", "--", Probe }, command.Arguments);
                PublicResult = await ReadAsync(command, cancellationToken);
                return PublicResult;
            }
            MutationRequests++;
            // Every physical mutation is blocked, including safe control cases.
            return new CommandResult { Status = CommandExecutionStatus.Failed, ExitCode = 97,
                StandardError = "Fixture blocked physical mutation dispatch." };
        }
        protected virtual Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }

    private sealed class NativeShell : RecordingShell, IDisposable
    {
        private readonly string _parent = Path.GetFullPath(Path.GetTempPath());
        private readonly string _name = $"git-check-attr-diagnostic-{Guid.NewGuid():N}.attributes";
        private readonly byte[] _content;
        public string AttributeFile { get; }
        public NativeShell(string content) : base(Success(string.Empty))
        {
            AttributeFile = Path.GetFullPath(Path.Combine(_parent, _name));
            Assert.Equal(_name, Path.GetRelativePath(_parent, AttributeFile));
            Assert.False(File.Exists(AttributeFile));
            Assert.False(Directory.Exists(AttributeFile));
            _content = Encoding.UTF8.GetBytes(content);
            using var stream = new FileStream(AttributeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(_content);
        }
        public Task<CommandResult> InspectAsync(bool includeProof) => ReadNativeAsync(
            includeProof ? ["check-attr", "-z", "filter", "merge", Proof, "--", Probe]
                : ["check-attr", "-z", "filter", "merge", "--", Probe], CancellationToken.None);
        protected override Task<CommandResult> ReadAsync(ShellCommand command, CancellationToken cancellationToken) =>
            ReadNativeAsync(command.Arguments, cancellationToken);
        private Task<CommandResult> ReadNativeAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var policy = GitCommandEnvironmentPolicy.CreateEnvironment();
            var environment = new Dictionary<string, string?>();
            foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP" })
                environment[key] = Environment.GetEnvironmentVariable(key);
            foreach (var pair in policy) environment[pair.Key] = pair.Value;
            // Only this read-only native invocation selects the exact owned bytes.
            // No production policy relaxation, driver, config, index, or object file.
            string[] nativeArguments = ["-c", $"core.attributesFile={AttributeFile}", .. arguments];
            var command = new ShellCommand("git", nativeArguments, Repository, Timeout: TimeSpan.FromSeconds(15),
                EnvironmentVariables: policy, ClearInheritedEnvironment: true);
            return new ProcessRunner(new AgentOptions { MaxCommandOutputLength = 8192 }).RunAsync(
                new ProcessInvocation("git", nativeArguments, Repository, environment, true), command, null, cancellationToken);
        }
        public void Dispose()
        {
            Assert.Equal(_name, Path.GetRelativePath(_parent, Path.GetFullPath(AttributeFile)));
            Assert.Equal((FileAttributes)0, File.GetAttributes(AttributeFile) & FileAttributes.ReparsePoint);
            Assert.Equal(_content, File.ReadAllBytes(AttributeFile));
            File.Delete(AttributeFile); // Exact verified CreateNew-owned file only; never directories or Git metadata.
        }
    }
}
