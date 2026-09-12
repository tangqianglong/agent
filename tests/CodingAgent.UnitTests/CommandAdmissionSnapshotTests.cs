using System.Collections;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class CommandAdmissionSnapshotTests
{
    private static readonly string Root = Directory.GetCurrentDirectory();
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false, "verb")]
    [InlineData(true, "verb")]
    [InlineData(false, "flag")]
    [InlineData(true, "flag")]
    [InlineData(false, "unicode")]
    [InlineData(true, "unicode")]
    [InlineData(false, "control")]
    [InlineData(true, "control")]
    public void Evaluate_PathCallbackCannotReplaceAuthorizedArguments(bool list, string mutation)
    {
        var arguments = Arguments(list);
        var callbacks = 0;
        var sut = Evaluator(new PausedBackend(), () =>
        {
            callbacks++;
            if (mutation == "verb") arguments[0] = "publish";
            else arguments[1] = mutation switch
            {
                "flag" => "--interactive",
                "unicode" => "e\u0301",
                _ => "secret\nargument"
            };
        });

        var approved = Passed(sut.Evaluate(Command(arguments)));

        Assert.Equal(1, callbacks);
        Assert.Equal(new[] { "build", "--nologo" }, approved.Arguments);
        Assert.NotSame(arguments, approved.Arguments);
    }

    [Theory]
    [InlineData("empty-add")]
    [InlineData("git-add")]
    [InlineData("git-replace")]
    public void Evaluate_PathCallbackCannotReplaceAuthorizedEnvironment(string mutation)
    {
        var git = mutation != "empty-add";
        var environment = Environment(git);
        var expected = environment.ToArray();
        var callbacks = 0;
        var sut = Evaluator(new PausedBackend(), () =>
        {
            callbacks++;
            environment[mutation == "git-replace" ? "GIT_CONFIG_NOSYSTEM" : "UNAUTHORIZED"] = "secret-value";
        });

        var approved = Passed(sut.Evaluate(Command(Arguments(false, git), environment, git)));

        Assert.Equal(1, callbacks);
        AssertEnvironment(expected, approved.EnvironmentVariables);
        Assert.NotSame(environment, approved.EnvironmentVariables);
    }

    [Theory]
    [InlineData(false, "null")]
    [InlineData(true, "null")]
    [InlineData(false, "empty")]
    [InlineData(true, "empty")]
    [InlineData(false, "git")]
    [InlineData(true, "git")]
    public void Evaluate_ResultOwnsDetachedReadOnlyCollections(bool list, string profile)
    {
        var git = profile == "git";
        var arguments = Arguments(list, git);
        var expectedArguments = arguments.ToArray();
        var environment = profile == "null" ? null : Environment(git);
        var expectedEnvironment = environment?.ToArray();
        var original = Command(arguments, environment, git) with
        {
            Timeout = TimeSpan.FromSeconds(17), ExternalExecutionIdentity = "synthetic-identity"
        };
        var approved = Passed(Evaluator(new PausedBackend()).Evaluate(original));

        arguments[0] = "publish";
        if (environment is not null) environment.Clear();
        Assert.Equal(expectedArguments, approved.Arguments);
        Assert.NotSame(arguments, approved.Arguments);
        var returnedArguments = Assert.IsAssignableFrom<IList<string>>(approved.Arguments);
        Assert.True(returnedArguments.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => returnedArguments[0] = "publish");
        Assert.Equal(original.Timeout, approved.Timeout);
        Assert.Equal(original.ExternalExecutionIdentity, approved.ExternalExecutionIdentity);
        Assert.Equal(original.ClearInheritedEnvironment, approved.ClearInheritedEnvironment);
        if (expectedEnvironment is null)
        {
            Assert.Null(approved.EnvironmentVariables);
        }
        else
        {
            AssertEnvironment(expectedEnvironment, approved.EnvironmentVariables);
            Assert.NotSame(environment, approved.EnvironmentVariables);
            var returnedEnvironment = Assert.IsAssignableFrom<IDictionary<string, string?>>(approved.EnvironmentVariables);
            Assert.True(returnedEnvironment.IsReadOnly);
            Assert.Throws<NotSupportedException>(() => returnedEnvironment["UNAUTHORIZED"] = "secret-value");
        }
    }

    [Theory]
    [InlineData("execute", false)]
    [InlineData("reconcile", false)]
    [InlineData("cleanup", false)]
    [InlineData("execute", true)]
    [InlineData("reconcile", true)]
    [InlineData("cleanup", true)]
    public async Task ShellTool_PendingBackendUsesOnlyAuthorizedSnapshot(string operation, bool mutateEnvironment)
    {
        var backend = new PausedBackend();
        var arguments = Arguments(true, mutateEnvironment);
        var environment = Environment(mutateEnvironment);
        var expectedArguments = arguments.ToArray();
        var expectedEnvironment = environment.ToArray();
        var tool = new ShellTool(backend, Evaluator(backend));
        var task = Start(tool, operation, Command(arguments, environment, mutateEnvironment), CancellationToken.None);
        try
        {
            await backend.Entered.Task.WaitAsync(TestTimeout);
            Assert.False(task.IsCompleted);
            if (mutateEnvironment) environment["GIT_CONFIG_NOSYSTEM"] = "0";
            else arguments[0] = "publish";
            backend.Release.TrySetResult(true);
            await task.WaitAsync(TestTimeout);
            Assert.Equal(1, backend.Uses);
            Assert.NotNull(backend.Observed);
            Assert.Equal(expectedArguments, backend.Observed.Arguments);
            AssertEnvironment(expectedEnvironment, backend.Observed.EnvironmentVariables);
            Assert.Equal(operation == "execute" ? null : "synthetic-external", backend.ExternalIdentity);
        }
        finally
        {
            backend.Release.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData("execute")]
    [InlineData("reconcile")]
    [InlineData("cleanup")]
    public async Task ShellTool_CancellationWhilePendingDoesNotUseCommand(string operation)
    {
        var backend = new PausedBackend();
        var tool = new ShellTool(backend, Evaluator(backend));
        using var cancellation = new CancellationTokenSource();
        var task = Start(tool, operation, Command(Arguments(false)), cancellation.Token);
        try
        {
            await backend.Entered.Task.WaitAsync(TestTimeout);
            cancellation.Cancel();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await task.WaitAsync(TestTimeout));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
            Assert.Equal(0, backend.Uses);
            Assert.Null(backend.Observed);
        }
        finally
        {
            backend.Release.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShellTool_RealDockerInvocationRemainsBoundToApprovalAcrossFreshAdmission(bool list)
    {
        var gate = new PausedAdmission();
        var runner = new CapturingRunner();
        var security = Security();
        var execution = new AgentExecutionOptions
        {
            Backend = "Docker", DockerExecutable = "/usr/local/bin/docker",
            DockerHost = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
            DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
            DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
            DockerTlsClientKeyPath = "/var/run/secrets/coding-agent/docker-client/key.pem",
            DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty",
            DockerInstanceId = "command-admission-snapshot-test",
            DockerImage = "mcr.microsoft.com/dotnet/sdk:10.0@sha256:" + new string('a', 64),
            ContainerUser = "1654:1654", NetworkMode = "none", RestoreNetworkMode = "none",
            PullPolicy = "never", ReadOnlyRootFileSystem = true
        };
        var backend = new DockerCommandExecutionBackend(execution,
            new AgentOptions { WorkspaceRoot = Path.Combine(Root, "managed") }, security, runner, gate,
            new FixedDockerExecutableIdentityProvider(DockerExecutableIdentityTestFixture.Create(execution.DockerExecutable)),
            new FixedDockerClientTlsMaterialIdentityProvider(execution));
        var tool = new ShellTool(backend, Evaluator(backend));
        var arguments = Arguments(list);
        var task = tool.ExecuteAsync(Command(arguments), CancellationToken.None);
        try
        {
            await gate.Entered.Task.WaitAsync(TestTimeout);
            Assert.Equal(DockerRuntimeOperationKind.CommandDispatch, gate.Operation);
            Assert.Equal(DockerRuntimeAdmissionFreshness.Fresh, gate.Freshness);
            Assert.Equal(0, runner.Calls);
            arguments[0] = "publish";
            arguments[1] = "--interactive";
            gate.Release.TrySetResult(true);
            var result = await task.WaitAsync(TestTimeout);
            Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
            Assert.Equal(1, runner.Calls);
            Assert.NotNull(runner.Invocation);
            Assert.NotNull(runner.LogicalCommand);
            Assert.Equal(new[] { "build", "--nologo" }, runner.LogicalCommand.Arguments);
            Assert.Equal(new[] { "dotnet", "build", "--nologo" }, runner.Invocation.Arguments.TakeLast(3));
            Assert.DoesNotContain("publish", runner.Invocation.Arguments);
            Assert.DoesNotContain("--interactive", runner.Invocation.Arguments);
        }
        finally
        {
            gate.Release.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData(257)]
    [InlineData(int.MaxValue)]
    public void Evaluate_OverCountArgumentsAreRejectedBeforeReadingElements(int count)
    {
        var arguments = new CountingArguments(count);
        Denied(Evaluator(new PausedBackend()).Evaluate(new ShellCommand("dotnet", arguments, Root)),
            CommandHardPolicyReasonCodes.ArgumentsInvalid);
        Assert.Equal(0, arguments.ElementReads);
        Assert.Equal(1, arguments.CountReads);
    }

    [Fact]
    public void Evaluate_EachCallerArgumentIsReadOnceAndThatVectorIsValidated()
    {
        var arguments = new CountingArguments(2);
        var approved = Passed(Evaluator(new PausedBackend()).Evaluate(new ShellCommand("dotnet", arguments, Root)));
        Assert.Equal(new[] { "build", "--nologo" }, approved.Arguments);
        Assert.Equal(2, arguments.ElementReads);
        Assert.Equal(1, arguments.CountReads);
    }

    [Theory]
    [InlineData("zero-extra")]
    [InlineData("enumeration-throws")]
    [InlineData("overcount")]
    [InlineData("fewer-than-count")]
    [InlineData("duplicate")]
    [InlineData("null-key")]
    [InlineData("long-name")]
    [InlineData("long-value")]
    [InlineData("negative-count")]
    [InlineData("count-throws")]
    [InlineData("null-enumerator")]
    public void Evaluate_MalformedEnvironmentFailsClosedWithoutLeakingValues(string mode)
    {
        var environment = new HostileEnvironment(mode);
        var result = Evaluator(new PausedBackend()).Evaluate(Command(Arguments(false), environment));
        Denied(result, CommandHardPolicyReasonCodes.EnvironmentRejected);
        Assert.DoesNotContain("secret-value", result.SafeRejectionMessage!);
        Assert.InRange(environment.ElementReads, 0, 128);
        Assert.Equal(1, environment.CountReads);
        if (mode == "overcount") Assert.Equal(0, environment.EnumerationStarts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Evaluate_SnapshotsPrecedeBackendIsolationCallbacks(bool mutateEnvironment)
    {
        var arguments = Arguments(false);
        var environment = Environment(false);
        var backend = new PausedBackend();
        var security = Security();
        security.CommandCapabilities["dotnet"].RequireIsolation = true;
        var sut = new CommandHardPolicyEvaluator(security, backend, new ProjectPathValidator(security));
        var callbacks = 0;
        backend.OnIsolation = () =>
        {
            callbacks++;
            if (mutateEnvironment) environment["UNAUTHORIZED"] = "secret-value";
            else arguments[1] = "--interactive";
        };

        var approved = Passed(sut.Evaluate(Command(arguments, environment)));

        Assert.Equal(1, callbacks);
        Assert.Equal(new[] { "build", "--nologo" }, approved.Arguments);
        Assert.NotNull(approved.EnvironmentVariables);
        Assert.Empty(approved.EnvironmentVariables);
    }

    private static IList<string> Arguments(bool list, bool git = false) =>
        list ? new List<string> { git ? "status" : "build", git ? "--short" : "--nologo" }
            : new[] { git ? "status" : "build", git ? "--short" : "--nologo" };

    private static Dictionary<string, string?> Environment(bool git) => git
        ? new Dictionary<string, string?>(GitCommandEnvironmentPolicy.CreateEnvironment(), StringComparer.Ordinal)
        : new Dictionary<string, string?>(StringComparer.Ordinal);

    private static ShellCommand Command(IList<string> arguments,
        IReadOnlyDictionary<string, string?>? environment = null, bool git = false) =>
        new(git ? "git" : "dotnet", (IReadOnlyList<string>)arguments, Root,
            EnvironmentVariables: environment, ClearInheritedEnvironment: git);

    private static AgentSecurityOptions Security() => new()
    {
        AllowedWorkspaceRoots = [Root], AllowedExecutables = ["dotnet", "git"]
    };

    private static CommandHardPolicyEvaluator Evaluator(ICommandExecutionBackend backend, Action? callback = null)
    {
        var security = Security();
        return new CommandHardPolicyEvaluator(security, backend,
            new CallbackValidator(new ProjectPathValidator(security), callback));
    }

    private static ShellCommand Passed(CommandHardPolicyEvaluation result)
    {
        Assert.Equal(CommandHardPolicyDisposition.Pass, result.Disposition);
        Assert.Equal(CommandHardPolicyReasonCodes.Passed, result.ReasonCode);
        Assert.Null(result.SafeRejectionMessage);
        Assert.NotNull(result.NormalizedCommand);
        return result.NormalizedCommand;
    }

    private static void Denied(CommandHardPolicyEvaluation result, string reason)
    {
        Assert.Equal(CommandHardPolicyDisposition.Deny, result.Disposition);
        Assert.Equal(reason, result.ReasonCode);
        Assert.Null(result.NormalizedCommand);
        Assert.False(string.IsNullOrWhiteSpace(result.SafeRejectionMessage));
    }

    private static void AssertEnvironment(IEnumerable<KeyValuePair<string, string?>> expected,
        IReadOnlyDictionary<string, string?>? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            actual.OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    private static Task Start(ShellTool tool, string operation, ShellCommand command, CancellationToken token) =>
        operation switch
        {
            "execute" => tool.ExecuteAsync(command, token),
            "reconcile" => tool.ReconcileAsync(command, "synthetic-external", token),
            "cleanup" => tool.CleanupExternalExecutionAsync(command, "synthetic-external", token),
            _ => throw new ArgumentException("Unknown synthetic operation.")
        };

    private sealed class CallbackValidator(IProjectPathValidator inner, Action? callback) : IProjectPathValidator
    {
        public string ValidateAndNormalize(string projectPath)
        {
            callback?.Invoke();
            return inner.ValidateAndNormalize(projectPath);
        }

        public string ResolveContainedPath(string projectPath, string relativePath) =>
            inner.ResolveContainedPath(projectPath, relativePath);
    }

    private sealed class PausedBackend : ICommandExecutionBackend
    {
        public string Name => "snapshot-test";
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnIsolation { get; set; }
        public ShellCommand? Observed { get; private set; }
        public string? ExternalIdentity { get; private set; }
        public int Uses { get; private set; }
        public bool IsIsolated(string executable) { OnIsolation?.Invoke(); return true; }
        private async Task UseAsync(ShellCommand command, string? identity, CancellationToken token)
        {
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            Observed = command with
            {
                Arguments = command.Arguments.ToArray(),
                EnvironmentVariables = command.EnvironmentVariables?.ToDictionary(pair => pair.Key, pair => pair.Value)
            };
            ExternalIdentity = identity;
            Uses++;
        }
        public async Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            await UseAsync(command, null, cancellationToken);
            return new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0 };
        }
        public async Task<CommandDispatchReconciliation> ReconcileAsync(
            ShellCommand command, string externalExecutionIdentity, CancellationToken cancellationToken)
        {
            await UseAsync(command, externalExecutionIdentity, cancellationToken);
            return new CommandDispatchReconciliation { Status = CommandDispatchReconciliationStatus.NotFound };
        }
        public Task CleanupExternalExecutionAsync(
            ShellCommand command, string externalExecutionIdentity, CancellationToken cancellationToken) =>
            UseAsync(command, externalExecutionIdentity, cancellationToken);
    }

    private sealed class PausedAdmission : IDockerRuntimeOperationAdmissionGate
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DockerRuntimeOperationKind? Operation { get; private set; }
        public DockerRuntimeAdmissionFreshness? Freshness { get; private set; }
        public async Task<DockerRuntimeOperationAdmissionDecision> CheckAsync(
            DockerRuntimeOperationKind operation, DockerRuntimeAdmissionFreshness freshness,
            CancellationToken cancellationToken = default)
        {
            Operation = operation; Freshness = freshness; Entered.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return DockerRuntimeOperationAdmissionDecision.Accepted("synthetic-test");
        }
    }

    private sealed class CapturingRunner : IProcessRunner
    {
        public int Calls { get; private set; }
        public ProcessInvocation? Invocation { get; private set; }
        public ShellCommand? LogicalCommand { get; private set; }
        public Task<CommandResult> RunAsync(ProcessInvocation invocation, ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup, CancellationToken cancellationToken)
        {
            Calls++; Invocation = invocation; LogicalCommand = logicalCommand;
            return Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0 });
        }
    }

    private sealed class CountingArguments(int count) : IReadOnlyList<string>
    {
        private int _verbReads;
        public int CountReads { get; private set; }
        public int ElementReads { get; private set; }
        public int Count { get { CountReads++; return count; } }
        public string this[int index]
        {
            get
            {
                ElementReads++;
                if (count > 256) throw new InvalidOperationException("Over-count elements must not be read.");
                return index == 0 ? (++_verbReads == 1 ? "build" : "publish") : "--nologo";
            }
        }
        public IEnumerator<string> GetEnumerator()
        {
            for (var index = 0; index < count; index++) yield return this[index];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class HostileEnvironment(string mode) : IReadOnlyDictionary<string, string?>
    {
        public int CountReads { get; private set; }
        public int EnumerationStarts { get; private set; }
        public int ElementReads { get; private set; }
        public int Count
        {
            get
            {
                CountReads++;
                return mode switch
                {
                    "overcount" => 129, "fewer-than-count" => 1, "duplicate" => 2,
                    "null-key" or "long-name" or "long-value" => 1, "negative-count" => -1,
                    "count-throws" => throw new InvalidOperationException("secret-value"), _ => 0
                };
            }
        }
        public IEnumerable<string> Keys => throw new NotSupportedException("secret-value");
        public IEnumerable<string?> Values => throw new NotSupportedException("secret-value");
        public string? this[string key] => throw new NotSupportedException("secret-value");
        public bool ContainsKey(string key) => throw new NotSupportedException("secret-value");
        public bool TryGetValue(string key, out string? value) => throw new NotSupportedException("secret-value");
        public IEnumerator<KeyValuePair<string, string?>> GetEnumerator()
        {
            EnumerationStarts++;
            return mode == "null-enumerator" ? null! : Entries().GetEnumerator();
        }
        private IEnumerable<KeyValuePair<string, string?>> Entries()
        {
            if (mode == "enumeration-throws") throw new InvalidOperationException("secret-value");
            if (mode == "fewer-than-count") yield break;
            ElementReads++;
            yield return new KeyValuePair<string, string?>(mode == "null-key" ? null! :
                mode == "long-name" ? new string('n', 257) : "UNAUTHORIZED",
                mode == "long-value" ? new string('v', 65_537) : "secret-value");
            if (mode == "duplicate")
            {
                ElementReads++;
                yield return new KeyValuePair<string, string?>("UNAUTHORIZED", "secret-value");
            }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
