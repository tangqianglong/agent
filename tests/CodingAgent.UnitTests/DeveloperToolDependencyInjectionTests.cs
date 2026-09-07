using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Security;
using CodingAgent.Infrastructure.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.UnitTests;

public sealed class DeveloperToolDependencyInjectionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-developer-tool-di-tests",
        Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("")]
    [InlineData("Controller-A")]
    [InlineData("-controller-a")]
    [InlineData("controller-a-")]
    [InlineData("controller/a")]
    public void AddCodingAgent_DockerWorkerRejectsInvalidInstanceIdBeforeBuildingProvider(string instanceId)
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentExecution:Backend"] = "Docker",
                ["AgentExecution:DockerExecutable"] = DockerExecutableIdentityTestFixture.CanonicalPath,
                ["AgentExecution:DockerInstanceId"] = instanceId
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true));

        Assert.Contains("AgentExecution:DockerInstanceId", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_DockerWorkerRejectsOutputLimitBelowCaptureMinimumBeforeRegistration()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:MaxCommandOutputLength"] =
                    (CommandCaptureContract.MinimumRetainedCharactersPerStream - 1).ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                ["AgentExecution:Backend"] = "Docker",
                ["AgentExecution:DockerExecutable"] = DockerExecutableIdentityTestFixture.CanonicalPath,
                ["AgentExecution:DockerInstanceId"] = "controller-a"
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true));

        Assert.Contains("Agent:MaxCommandOutputLength", exception.Message, StringComparison.Ordinal);
        Assert.Contains(
            CommandCaptureContract.MinimumRetainedCharactersPerStream.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            exception.Message,
            StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_ApiOnlyRoleDoesNotOwnDockerResources()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentExecution:Backend"] = "Docker",
                ["AgentExecution:DockerExecutable"] = DockerExecutableIdentityTestFixture.CanonicalPath,
                ["Agent:MaxCommandOutputLength"] = "1",
                ["AgentExecution:DockerInstanceId"] = string.Empty
            })
            .Build();
        var services = new ServiceCollection();

        services.AddCodingAgent(configuration, runsWorker: false);

        Assert.NotEmpty(services);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IDockerDaemonProbe));
        var admission = Assert.Single(
            services,
            descriptor => descriptor.ServiceType == typeof(IDockerRuntimeOperationAdmissionGate));
        Assert.IsType<AllowAllDockerRuntimeOperationAdmissionGate>(admission.ImplementationInstance);
    }

    [Fact]
    public void AddCodingAgent_HostWorkerDoesNotRegisterDockerProbeAndUsesAllowAllAdmission()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:MaxCommandOutputLength"] = "1",
                ["AgentExecution:Backend"] = "Host"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddCodingAgent(configuration, runsWorker: true);

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IDockerDaemonProbe));
        var admission = Assert.Single(
            services,
            descriptor => descriptor.ServiceType == typeof(IDockerRuntimeOperationAdmissionGate));
        Assert.IsType<AllowAllDockerRuntimeOperationAdmissionGate>(admission.ImplementationInstance);
    }

    [Fact]
    public void AddCodingAgent_DockerWorkerRegistersDaemonProbeWithoutRequiringPinOutsideProduction()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentExecution:Backend"] = "Docker",
                ["AgentExecution:DockerExecutable"] = DockerExecutableIdentityTestFixture.CanonicalPath,
                ["AgentExecution:DockerInstanceId"] = "controller-a",
                ["AgentExecution:DockerExpectedDaemonId"] = string.Empty
            })
            .Build();
        var services = new ServiceCollection();

        services.AddCodingAgent(configuration, runsWorker: true);

        var probe = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IDockerDaemonProbe));
        Assert.NotNull(probe.ImplementationFactory);
        var admission = Assert.Single(
            services,
            descriptor => descriptor.ServiceType == typeof(IDockerRuntimeOperationAdmissionGate));
        Assert.Equal(typeof(DockerDaemonRuntimeOperationAdmissionGate), admission.ImplementationType);
    }

    [Theory]
    [InlineData("contains\nnewline")]
    [InlineData("contains\ttab")]
    public void AddCodingAgent_DockerWorkerRejectsInvalidConfiguredDaemonIdBeforeRegistration(string daemonId)
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentExecution:Backend"] = "Docker",
                ["AgentExecution:DockerExecutable"] = DockerExecutableIdentityTestFixture.CanonicalPath,
                ["AgentExecution:DockerInstanceId"] = "controller-a",
                ["AgentExecution:DockerExpectedDaemonId"] = daemonId
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true));

        Assert.Contains("AgentExecution:DockerExpectedDaemonId", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(61)]
    public void AddCodingAgent_DockerWorkerRejectsInvalidProbeTimeoutBeforeRegistration(int timeoutSeconds)
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentExecution:Backend"] = "Docker",
                ["AgentExecution:DockerExecutable"] = DockerExecutableIdentityTestFixture.CanonicalPath,
                ["AgentExecution:DockerInstanceId"] = "controller-a",
                ["AgentExecution:DockerProbeTimeoutSeconds"] = timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true));

        Assert.Contains("AgentExecution:DockerProbeTimeoutSeconds", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public async Task AddCodingAgent_InjectsDurableStoreLeaseAndFileExecutorIntoDeveloperTools()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(Path.Combine(source, "src"));
        await File.WriteAllTextAsync(Path.Combine(source, "src", "A.cs"), "public class A {}\n");
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:WorkspaceRoot"] = Path.Combine(_root, "managed"),
                ["AgentSecurity:AllowedWorkspaceRoots:0"] = _root
            })
            .Build();
        var services = new ServiceCollection();
        services.AddCodingAgent(configuration);
        var store = new DurableStoreStub();
        var dotnet = new RecordingDotnetTool();
        services.Replace(ServiceDescriptor.Singleton<IDurableOperationStore>(store));
        services.Replace(ServiceDescriptor.Singleton<IDotnetTool>(dotnet));
        await using var provider = services.BuildServiceProvider();
        var executor = provider.GetRequiredService<IDeveloperToolExecutor>();
        var fileExecutor = provider.GetRequiredService<IDurableFileMutationExecutor>();
        Assert.IsType<DurableFileMutationExecutor>(fileExecutor);
        var registeredAccessor = provider.GetRequiredService<IAgentExecutionLeaseAccessor>();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("c9ed58ce-7a0c-41d0-a15c-eb5a9fbd61b1"),
            Guid.Parse("3698d898-74d1-44b3-a07e-c4277c9297c8"),
            "developer/di-test");
        var step = new TaskStep
        {
            Id = "step",
            Title = "build",
            Description = "build",
            RequiredRole = "Developer",
            AllowedPaths = ["src/**"],
            TargetFiles = ["src/A.cs"],
            AcceptanceCriteria = ["builds"]
        };
        var context = new DeveloperContext(
            step,
            new TaskPlan { Goal = "verify DI", Steps = [step] },
            new ProjectIndex { ProjectPath = source },
            null,
            null,
            CommandWorkspace: workspace);
        var jobId = Guid.Parse("ad18039c-9c6e-4e44-aeea-e79a8f284c31");
        var checkpointLease = new AgentJournalExecutionLease(
            jobId,
            OperationIdentity.CreateRunId(jobId, 1),
            OperationIdentity.CreateRunAttemptId(jobId, 1),
            1,
            "developer-di-worker",
            1,
            "developer-di-worker/v1",
            "developer-di-orchestrator/v1",
            20);
        DeveloperToolSession session;
        using (registeredAccessor.Push(checkpointLease))
            session = await executor.OpenAsync(context, CancellationToken.None);

        try
        {
            var operation = new DurableOperationContext(
                "developer/command/round/0001",
                "execute",
                workspace.WorkingDirectoryIdentity,
                workspace.WorkspaceId,
                workspace.WorkspaceGeneration);

            await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
                executor.ExecuteAsync(
                    session,
                    new BuildAction(),
                    operation,
                    CancellationToken.None));

            var target = Path.Combine(session.WorkingPath, "src", "A.cs");
            var before = await File.ReadAllBytesAsync(target);
            var after = System.Text.Encoding.UTF8.GetBytes("public class A { public int Value => 1; }\n");
            var fileRoot = DeveloperDurableOperationContextFactory.CreateFileAction(
                "developer/di-test",
                1,
                workspace);
            var fileOperation = fileRoot.ForAction(
                DurableFileMutationIdentity.CreateActionKey("src/A.cs"));
            await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
                fileExecutor.ExecuteAsync(
                    new DurableFileMutationRequest(
                        fileOperation,
                        target,
                        "src/A.cs",
                        DurableFileMutationKind.Update,
                        before,
                        after,
                        "di-test/v1"),
                    CancellationToken.None));

            Assert.Equal(before, await File.ReadAllBytesAsync(target));
            Assert.Null(registeredAccessor.Current);
            Assert.Equal(0, dotnet.ExecutionCount);
        }
        finally
        {
            await executor.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public void DurableCommandExecutor_DoesNotExposePublicBypassConstructors()
    {
        Assert.Empty(typeof(DurableCommandExecutor).GetConstructors());
    }

    [Fact]
    public void AddCodingAgent_RegistersCanonicalAuthorizationAndFailClosedApprovalResolver()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .Build();
        var services = new ServiceCollection();

        services.AddCodingAgent(configuration, runsWorker: false);

        using var provider = services.BuildServiceProvider();
        var policy = Assert.IsType<ConfiguredCommandAuthorizationPolicy>(
            provider.GetRequiredService<ICommandAuthorizationPolicy>());
        Assert.Equal(
            CommandAuthorizationDisposition.Deny,
            policy.Evaluate(new ShellCommand("powershell", ["invoke"], _root)).Disposition);
        Assert.Same(
            FailClosedDurableCommandApprovalResolver.Instance,
            provider.GetRequiredService<IDurableCommandApprovalResolver>());
        Assert.IsType<CommandHardPolicyEvaluator>(
            provider.GetRequiredService<ICommandHardPolicyEvaluator>());
    }

    [Fact]
    public void AddCodingAgent_ProductionWorkerRejectsMissingReceiptAuthenticationMaterial()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:RequireAuthenticatedDeveloperVerificationBeforeFinish"] = "true"
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true, isProduction: true));

        Assert.Contains("DeveloperReceiptAuthentication", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_ApiOnlyRoleRejectsWorkerSigningMaterial()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DeveloperReceiptAuthentication:Enabled"] = "true",
                ["DeveloperReceiptAuthentication:SigningKeyPath"] = Path.Combine(_root, "signing-key.pem"),
                ["DeveloperReceiptAuthentication:TrustBundlePath"] = Path.Combine(_root, "trust-bundle.json"),
                ["DeveloperReceiptAuthentication:TrustBundleSha256"] = new string('a', 64),
                ["DeveloperReceiptAuthentication:MinimumTrustBundleSequence"] = "1"
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Contains("only on a Worker host", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public async Task AddCodingAgent_EnabledReceiptAuthentication_IsAlwaysWrappedByBoundedBoundary()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("di-boundary");
        var options = fixture.CreateOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DeveloperReceiptAuthentication:Enabled"] = "true",
                ["DeveloperReceiptAuthentication:SigningKeyPath"] = options.SigningKeyPath,
                ["DeveloperReceiptAuthentication:TrustBundlePath"] = options.TrustBundlePath,
                ["DeveloperReceiptAuthentication:TrustBundleSha256"] = options.TrustBundleSha256,
                ["DeveloperReceiptAuthentication:MinimumTrustBundleSequence"] = "1",
                ["DeveloperReceiptAuthentication:SignTimeoutSeconds"] = "10",
                ["DeveloperReceiptAuthentication:SignCancellationGraceSeconds"] = "2",
                ["DeveloperReceiptAuthentication:MaxConcurrentSignOperations"] = "2"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddCodingAgent(configuration, runsWorker: true);
        Assert.Contains(
            services,
            descriptor =>
                descriptor.ServiceType == typeof(IHostedService) &&
                descriptor.ImplementationType ==
                    typeof(DeveloperReceiptAuthenticationBoundaryStartupValidator));
        Assert.DoesNotContain(
            services,
            descriptor => descriptor.ServiceType ==
                typeof(DeveloperReceiptAuthenticationBoundaryGuard));
        using var provider = services.BuildServiceProvider();

        var authenticator = provider.GetRequiredService<IDeveloperReceiptAuthenticator>();
        var authentication = await authenticator.SignAsync(
            "developer-test-domain/v1",
            new byte[] { 1, 2, 3 },
            CancellationToken.None);

        Assert.IsType<CodingAgent.Infrastructure.Security.BoundedDeveloperReceiptAuthenticator>(authenticator);
        Assert.Equal(key.KeyId, authentication.KeyId);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class RecordingDotnetTool : IDotnetTool
    {
        public int ExecutionCount { get; private set; }

        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            return Task.FromResult(Success());
        }

        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            return Task.FromResult(Success());
        }

        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            return Task.FromResult(Success());
        }

        private static CommandResult Success() => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = "build",
            ExitCode = 0
        };
    }

    private sealed class DurableStoreStub : IDurableOperationStore
    {
        public bool IsDurable => true;

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(AgentJournalExecutionLease lease, DurableOperationDefinition definition, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(AgentJournalExecutionLease lease, Guid operationId, string externalIdentity, CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default) => throw new NotSupportedException();
        public Task<DurableOperationSnapshot> ObserveAsync(AgentJournalExecutionLease lease, Guid operationId, string observationType, string receiptJson, string receiptHash, short receiptSchemaVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DurableOperationSnapshot> VerifyAsync(AgentJournalExecutionLease lease, Guid operationId, string verificationHash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid operationId, string failureClass, string errorCode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
