using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class DurableCommandApprovalFlowTests
{
    private static readonly Guid JobId = Guid.Parse("41414141-4141-4141-4141-414141414141");
    private static readonly Guid WorkspaceId = Guid.Parse("42424242-4242-4242-4242-424242424242");
    private static readonly Guid WorkspaceGeneration = Guid.Parse("43434343-4343-4343-4343-434343434343");
    private static readonly AgentJournalExecutionLease Lease = new(
        JobId,
        OperationIdentity.CreateRunId(JobId, 1),
        OperationIdentity.CreateRunAttemptId(JobId, 1),
        1,
        "approval-flow-worker",
        17,
        "approval-flow-worker/v1",
        "approval-flow-orchestrator/v1",
        8);
    private static readonly AgentWriterArtifactIdentity ToolArtifact = new(
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        new string('e', 64));

    [Fact]
    public async Task RequireApproval_OrdersPoliciesPrepareResolverAuthorizeAndPassesExactProof()
    {
        var events = new List<string>();
        var store = new RecordingStore(events);
        DurableCommandApprovalBinding? resolvedBinding = null;
        var hard = HardPolicy(events, command => command with
        {
            FileName = "dotnet",
            WorkingDirectory = Directory.GetCurrentDirectory()
        });
        var authorization = AuthorizationPolicy(events, CommandAuthorizationDisposition.RequireApproval);
        var resolver = new DelegateResolver(events, binding =>
        {
            resolvedBinding = binding;
            return DurableCommandApprovalResolution.Granted(
                new DurableCommandApprovalProof(Guid.NewGuid(), binding));
        });
        var dispatcher = new RecordingDispatcher(events);

        var result = await ExecuteAsync(
            CreateRequest("DOTNET.EXE"),
            store,
            hard,
            authorization,
            resolver,
            dispatcher);

        Assert.True(result.IsSuccess);
        Assert.Equal(["hard", "auth", "prepare", "resolve", "authorize", "dispatch"], events.Take(6));
        Assert.NotNull(resolvedBinding);
        Assert.NotNull(store.LastApprovalRequirement.Proof);
        Assert.Same(resolvedBinding, store.LastApprovalRequirement.Proof!.Binding);
        Assert.Equal(
            DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion,
            resolvedBinding.RequestSchemaVersion);
        Assert.Equal(
            DurableCommandApprovalFlowContractProtocol.CommandFingerprintSchemaVersion,
            resolvedBinding.CommandFingerprintSchemaVersion);
        Assert.Matches("^[0-9a-f]{64}$", resolvedBinding.CommandFingerprintSha256);
        Assert.Equal(
            DurableCommandApprovalFlowContractProtocol.WorkspaceFingerprintSchemaVersion,
            resolvedBinding.WorkspaceFingerprintSchemaVersion);
        Assert.Equal(new string('a', 64), resolvedBinding.WorkspaceFingerprintSha256);
        Assert.Equal(CommandHardPolicyContract.CurrentSchemaVersion, resolvedBinding.HardPolicySchemaVersion);
        Assert.Equal(new string('1', 64), resolvedBinding.HardPolicySha256);
        Assert.Equal(
            CommandAuthorizationPolicyContract.CurrentSchemaVersion,
            resolvedBinding.AuthorizationPolicySchemaVersion);
        Assert.Equal(new string('2', 64), resolvedBinding.AuthorizationPolicySha256);
        Assert.Equal(
            CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
            resolvedBinding.ExecutionEnvironmentSchemaVersion);
        Assert.Equal(new string('3', 64), resolvedBinding.ExecutionEnvironmentSha256);
        Assert.Equal(
            CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
            resolvedBinding.TargetEnvironmentSchemaVersion);
        Assert.Equal(new string('4', 64), resolvedBinding.TargetEnvironmentSha256);
        Assert.Equal(ToolArtifact.SchemaVersion, resolvedBinding.ToolArtifactSchemaVersion);
        Assert.Equal(ToolArtifact.Sha256, resolvedBinding.ToolArtifactSha256);
        Assert.Equal(store.LastDefinition!.InputHash, resolvedBinding.OperationInputHash);
        Assert.Matches("^[0-9a-f]{64}$", resolvedBinding.OperationInputHash);
        Assert.Equal(DurableCommandExecutionContractProtocol.CurrentSchemaVersion,
            store.LastDefinition.CommandExecutionContract!.SchemaVersion);
        Assert.Equal(CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
            store.LastDefinition.CommandExecutionContract.TargetEnvironmentSchemaVersion);
        Assert.Equal(1, dispatcher.DispatchCount);
    }

    [Fact]
    public async Task HardPolicyNormalizationChangesIdentityAndOnlyNormalizedCommandReachesPersistenceInputs()
    {
        var rawRequest = CreateRequest("DOTNET.EXE");
        var normalizedStore = new RecordingStore([]);
        var normalizedEnvironment = new RecordingEnvironmentFingerprintProvider();

        await ExecuteAsync(
            rawRequest,
            normalizedStore,
            HardPolicy([], command => command with
            {
                FileName = "dotnet",
                WorkingDirectory = Directory.GetCurrentDirectory()
            }),
            AuthorizationPolicy([], CommandAuthorizationDisposition.Allow),
            new DelegateResolver([], _ => throw new InvalidOperationException("Resolver must not run.")),
            new RecordingDispatcher([]),
            normalizedEnvironment);

        var rawStore = new RecordingStore([]);
        await ExecuteAsync(
            rawRequest,
            rawStore,
            HardPolicy([], command => command with { WorkingDirectory = Directory.GetCurrentDirectory() }),
            AuthorizationPolicy([], CommandAuthorizationDisposition.Allow),
            new DelegateResolver([], _ => throw new InvalidOperationException("Resolver must not run.")),
            new RecordingDispatcher([]));

        Assert.Equal("dotnet", normalizedEnvironment.LastCommand!.FileName);
        Assert.NotEqual(rawStore.LastDefinition!.OperationId, normalizedStore.LastDefinition!.OperationId);
        Assert.NotEqual(rawStore.LastDefinition.InputHash, normalizedStore.LastDefinition.InputHash);
    }

    [Fact]
    public async Task AuthorizationCannotMutateTheNormalizedCommandSnapshotUsedForIdentity()
    {
        var arguments = new List<string> { "build" };
        var environment = new Dictionary<string, string?>
        {
            ["TEST_TOKEN"] = "original"
        };
        var request = CreateRequest() with
        {
            Command = new ShellCommand(
                "dotnet",
                arguments,
                Directory.GetCurrentDirectory(),
                EnvironmentVariables: environment)
        };
        var authorization = new DelegateAuthorizationPolicy([], normalizedCommand =>
        {
            Assert.Throws<NotSupportedException>(() =>
            {
                ((IList<string>)normalizedCommand.Arguments)[0] = "test";
            });
            Assert.Throws<NotSupportedException>(() =>
            {
                ((IDictionary<string, string?>)normalizedCommand.EnvironmentVariables!)["TEST_TOKEN"] = "changed";
            });
            return new CommandAuthorizationEvaluation(
                CommandAuthorizationDisposition.Allow,
                CommandAuthorizationPolicyContract.CurrentSchemaVersion,
                "command-authorization-test-decision",
                new string('2', 64));
        });

        await ExecuteAsync(
            request,
            new RecordingStore([]),
            HardPolicy([]),
            authorization,
            new DelegateResolver([], _ => throw new InvalidOperationException("Resolver must not run.")),
            new RecordingDispatcher([]));

        Assert.Equal("build", arguments[0]);
        Assert.Equal("original", environment["TEST_TOKEN"]);
    }

    [Fact]
    public async Task ExactCommandBindingChangesWhenNormalizedWorkingDirectoryChanges()
    {
        var firstPath = Path.GetFullPath(Directory.GetCurrentDirectory());
        var secondPath = Path.GetPathRoot(firstPath) ?? Path.GetFullPath(Path.GetTempPath());
        Assert.NotEqual(firstPath, secondPath);

        DurableCommandApprovalBinding? firstBinding = null;
        var firstRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with { WorkingDirectory = firstPath }
        };
        await Assert.ThrowsAsync<DurableCommandApprovalWaitException>(() => ExecuteAsync(
            firstRequest,
            new RecordingStore([]),
            HardPolicy([], command => command with
            {
                FileName = "dotnet",
                WorkingDirectory = Path.GetFullPath(command.WorkingDirectory)
            }),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], binding =>
            {
                firstBinding = binding;
                return DurableCommandApprovalResolution.Missing;
            }),
            new RecordingDispatcher([])));

        DurableCommandApprovalBinding? secondBinding = null;
        var secondRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with { WorkingDirectory = secondPath }
        };
        await Assert.ThrowsAsync<DurableCommandApprovalWaitException>(() => ExecuteAsync(
            secondRequest,
            new RecordingStore([]),
            HardPolicy([], command => command with
            {
                FileName = "dotnet",
                WorkingDirectory = Path.GetFullPath(command.WorkingDirectory)
            }),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], binding =>
            {
                secondBinding = binding;
                return DurableCommandApprovalResolution.Missing;
            }),
            new RecordingDispatcher([])));

        Assert.NotNull(firstBinding);
        Assert.NotNull(secondBinding);
        Assert.NotEqual(firstBinding.CommandFingerprintSha256, secondBinding.CommandFingerprintSha256);
    }

    [Fact]
    public async Task HardPolicyDenyFailsBeforeAuthorizationPrepareOrBackend()
    {
        var events = new List<string>();
        var store = new RecordingStore(events);
        var dispatcher = new RecordingDispatcher(events);
        var hard = new DelegateHardPolicyEvaluator(events, _ => new CommandHardPolicyEvaluation(
            CommandHardPolicyDisposition.Deny,
            null,
            1,
            "command-hard-policy-denied",
            "safe",
            new string('1', 64)));
        var authorization = AuthorizationPolicy(events, CommandAuthorizationDisposition.Allow);
        var resolver = new DelegateResolver(events, _ => DurableCommandApprovalResolution.Missing);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ExecuteAsync(
            CreateRequest(), store, hard, authorization, resolver, dispatcher));

        Assert.Equal(["hard"], events);
        Assert.Equal(0, store.PrepareCount);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Fact]
    public async Task AuthorizationDenyFailsBeforePrepareResolverOrBackend()
    {
        var events = new List<string>();
        var store = new RecordingStore(events);
        var dispatcher = new RecordingDispatcher(events);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy(events),
            AuthorizationPolicy(events, CommandAuthorizationDisposition.Deny),
            new DelegateResolver(events, _ => DurableCommandApprovalResolution.Missing),
            dispatcher));

        Assert.Equal(["hard", "auth"], events);
        Assert.Equal(0, store.PrepareCount);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("digest")]
    [InlineData("reason")]
    public async Task InvalidHardPolicyContractFailsClosedBeforeAuthorizationOrPersistence(string defect)
    {
        var events = new List<string>();
        var store = new RecordingStore(events);
        var dispatcher = new RecordingDispatcher(events);
        var hard = new DelegateHardPolicyEvaluator(events, command =>
        {
            var valid = new CommandHardPolicyEvaluation(
                CommandHardPolicyDisposition.Pass,
                command,
                CommandHardPolicyContract.CurrentSchemaVersion,
                CommandHardPolicyReasonCodes.Passed,
                null,
                new string('1', 64));
            return defect switch
            {
                "schema" => valid with { PolicySchemaVersion = 0 },
                "digest" => valid with { PolicySha256 = new string('A', 64) },
                "reason" => valid with { ReasonCode = "command_hard_policy_invalid" },
                _ => throw new ArgumentOutOfRangeException(nameof(defect))
            };
        });

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => ExecuteAsync(
            CreateRequest(),
            store,
            hard,
            AuthorizationPolicy(events, CommandAuthorizationDisposition.Allow),
            new DelegateResolver(events, _ => DurableCommandApprovalResolution.Missing),
            dispatcher));

        Assert.Equal(["hard"], events);
        Assert.Equal(0, store.PrepareCount);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("digest")]
    [InlineData("reason")]
    public async Task InvalidAuthorizationPolicyContractFailsClosedBeforePersistence(string defect)
    {
        var events = new List<string>();
        var store = new RecordingStore(events);
        var dispatcher = new RecordingDispatcher(events);
        var authorization = new DelegateAuthorizationPolicy(events, _ =>
        {
            var valid = new CommandAuthorizationEvaluation(
                CommandAuthorizationDisposition.Allow,
                CommandAuthorizationPolicyContract.CurrentSchemaVersion,
                "command-authorization-test-decision",
                new string('2', 64));
            return defect switch
            {
                "schema" => valid with { PolicySchemaVersion = 0 },
                "digest" => valid with { PolicySha256 = new string('B', 64) },
                "reason" => valid with
                {
                    ReasonCode = new string('a',
                    CommandPolicyEvaluationContract.MaximumReasonCodeCharacters + 1)
                },
                _ => throw new ArgumentOutOfRangeException(nameof(defect))
            };
        });

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy(events),
            authorization,
            new DelegateResolver(events, _ => DurableCommandApprovalResolution.Missing),
            dispatcher));

        Assert.Equal(["hard", "auth"], events);
        Assert.Equal(0, store.PrepareCount);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Theory]
    [InlineData("hard")]
    [InlineData("authorization")]
    public async Task PolicyFailuresDoNotExposeRawCommandPathOrEnvironment(string stage)
    {
        const string secretArgument = "raw-secret-argument";
        const string secretEnvironment = "raw-secret-environment";
        var secretPath = Path.Combine(Path.GetTempPath(), "raw-secret-command-path");
        var request = CreateRequest() with
        {
            Command = new ShellCommand(
                "dotnet",
                ["build", secretArgument],
                secretPath,
                EnvironmentVariables: new Dictionary<string, string?>
                {
                    ["SECRET_TOKEN"] = secretEnvironment
                })
        };
        var rawFailure = $"{secretArgument}|{secretEnvironment}|{secretPath}";
        var events = new List<string>();
        var store = new RecordingStore(events);
        var dispatcher = new RecordingDispatcher(events);
        ICommandHardPolicyEvaluator hard = stage == "hard"
            ? new DelegateHardPolicyEvaluator(events, _ => throw new DurableOperationIntegrityException(rawFailure))
            : HardPolicy(events, command => command with { WorkingDirectory = Directory.GetCurrentDirectory() });
        ICommandAuthorizationPolicy authorization = stage == "authorization"
            ? new DelegateAuthorizationPolicy(events, _ => throw new DurableOperationIntegrityException(rawFailure))
            : AuthorizationPolicy(
                events,
                stage == "resolver"
                    ? CommandAuthorizationDisposition.RequireApproval
                    : CommandAuthorizationDisposition.Allow);
        IDurableCommandApprovalResolver resolver =
            new DelegateResolver(events, _ => DurableCommandApprovalResolution.Missing);

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => ExecuteAsync(
            request, store, hard, authorization, resolver, dispatcher));

        Assert.Null(error.InnerException);
        Assert.DoesNotContain(secretArgument, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretEnvironment, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Fact]
    public async Task ResolverPreservesTypedDurableFailureClassification()
    {
        DurableOperationException[] failures =
        [
            new DurableOperationDeterminismException("determinism"),
            new DurableOperationLeaseRejectedException("lease"),
            new DurableOperationIntegrityException("integrity")
        ];

        foreach (var expected in failures)
        {
            var actual = await Record.ExceptionAsync(() => ExecuteAsync(
                CreateRequest(),
                new RecordingStore([]),
                HardPolicy([]),
                AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
                new DelegateResolver([], _ => throw expected),
                new RecordingDispatcher([])));

            Assert.Same(expected, actual);
        }
    }

    [Fact]
    public async Task UnknownResolverFailureIsWrappedFailClosedWithOriginalCause()
    {
        var cause = new InvalidOperationException("resolver transport failure");

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => ExecuteAsync(
            CreateRequest(),
            new RecordingStore([]),
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], _ => throw cause),
            new RecordingDispatcher([])));

        Assert.Equal("Command approval resolution failed closed.", error.Message);
        Assert.Same(cause, error.InnerException);
    }

    [Theory]
    [InlineData(DurableCommandApprovalResolutionStatus.Missing)]
    [InlineData(DurableCommandApprovalResolutionStatus.Pending)]
    public async Task MissingOrPendingThrowsTypedWaitWithoutAuthorizationOrBackend(
        DurableCommandApprovalResolutionStatus status)
    {
        const string secretArgument = "secret-argument-value";
        const string secretEnvironment = "secret-environment-value";
        var secretPath = Path.Combine(Path.GetTempPath(), "secret-command-path");
        var request = CreateRequest() with
        {
            Command = new ShellCommand(
                "dotnet",
                ["build", secretArgument],
                secretPath,
                EnvironmentVariables: new Dictionary<string, string?>
                {
                    ["SECRET_TOKEN"] = secretEnvironment
                })
        };
        var store = new RecordingStore([]);
        var dispatcher = new RecordingDispatcher([]);
        var resolution = status == DurableCommandApprovalResolutionStatus.Missing
            ? DurableCommandApprovalResolution.Missing
            : DurableCommandApprovalResolution.Pending;

        var error = await Assert.ThrowsAsync<DurableCommandApprovalWaitException>(() => ExecuteAsync(
            request,
            store,
            HardPolicy([], command => command with { WorkingDirectory = Directory.GetCurrentDirectory() }),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], _ => resolution),
            dispatcher));

        Assert.Equal(status, error.Status);
        Assert.Equal(Lease, error.Lease);
        Assert.Equal(store.LastDefinition!.OperationId, error.OperationId);
        Assert.Equal(store.LastDefinition.InputHash, error.Binding.OperationInputHash);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
        Assert.DoesNotContain(secretArgument, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretEnvironment, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(DurableCommandApprovalResolutionStatus.Denied)]
    [InlineData(DurableCommandApprovalResolutionStatus.Expired)]
    public async Task DeniedOrExpiredThrowsTypedTerminalRejection(
        DurableCommandApprovalResolutionStatus status)
    {
        var resolution = status == DurableCommandApprovalResolutionStatus.Denied
            ? DurableCommandApprovalResolution.Denied
            : DurableCommandApprovalResolution.Expired;
        var store = new RecordingStore([]);
        var dispatcher = new RecordingDispatcher([]);

        var error = await Assert.ThrowsAsync<DurableCommandApprovalRejectedException>(() => ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], _ => resolution),
            dispatcher));

        Assert.Equal(status, error.Status);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Fact]
    public async Task GrantedProofForWrongBindingFailsClosedBeforeAuthorization()
    {
        var store = new RecordingStore([]);
        var dispatcher = new RecordingDispatcher([]);
        var resolver = new DelegateResolver([], binding =>
            DurableCommandApprovalResolution.Granted(
                new DurableCommandApprovalProof(Guid.NewGuid(), CopyWithCommandHash(
                    binding,
                    new string('f', 64)))));

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            resolver,
            dispatcher));

        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Fact]
    public async Task ConsumedApprovalWithPreparedOperationIsIntegrityFailure()
    {
        var store = new RecordingStore([]);
        var dispatcher = new RecordingDispatcher([]);

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], _ => DurableCommandApprovalResolution.Consumed),
            dispatcher));

        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Fact]
    public async Task ConsumedApprovalWithDispatchedOperationReconcilesWithoutAuthorizeOrRedispatch()
    {
        var store = new RecordingStore([], DurableOperationStatus.Dispatched);
        var dispatcher = new RecordingDispatcher([])
        {
            Reconciliation = new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.Completed,
                Result = SuccessResult()
            }
        };

        var result = await ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], _ => DurableCommandApprovalResolution.Consumed),
            dispatcher);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
        Assert.Equal(1, dispatcher.ReconcileCount);
    }

    [Theory]
    [InlineData(DurableCommandApprovalResolutionStatus.Missing)]
    [InlineData(DurableCommandApprovalResolutionStatus.Pending)]
    public async Task MissingOrPendingApprovalCannotBypassVerifiedRecovery(
        DurableCommandApprovalResolutionStatus status)
    {
        var store = new RecordingStore([]);
        var dispatcher = new RecordingDispatcher([]);
        await ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.Allow),
            new DelegateResolver([], _ => throw new InvalidOperationException("Resolver must not run.")),
            dispatcher);
        var authorizeCount = store.AuthorizeCount;
        var dispatchCount = dispatcher.DispatchCount;
        var resolution = status == DurableCommandApprovalResolutionStatus.Missing
            ? DurableCommandApprovalResolution.Missing
            : DurableCommandApprovalResolution.Pending;

        var error = await Assert.ThrowsAsync<DurableCommandApprovalWaitException>(() => ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], _ => resolution),
            dispatcher));

        Assert.Equal(status, error.Status);
        Assert.Equal(authorizeCount, store.AuthorizeCount);
        Assert.Equal(dispatchCount, dispatcher.DispatchCount);
    }

    [Fact]
    public async Task GrantedApprovalWithDispatchedOperationIsIntegrityFailureWithoutSecondConsume()
    {
        var store = new RecordingStore([], DurableOperationStatus.Dispatched);
        var dispatcher = new RecordingDispatcher([]);
        var resolver = new DelegateResolver([], binding => DurableCommandApprovalResolution.Granted(
            new DurableCommandApprovalProof(Guid.NewGuid(), binding)));

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            resolver,
            dispatcher));

        Assert.Equal(1, resolver.CallCount);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    [Theory]
    [InlineData(DurableOperationStatus.Observed)]
    [InlineData(DurableOperationStatus.Verified)]
    public async Task ConsumedApprovalWithObservedOrVerifiedOperationNeverAuthorizesOrRedispatches(
        DurableOperationStatus recoveryStatus)
    {
        var store = new RecordingStore([]);
        var dispatcher = new RecordingDispatcher([]);
        await ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.Allow),
            new DelegateResolver([], _ => throw new InvalidOperationException("Resolver must not run.")),
            dispatcher);
        store.ForceStatus(recoveryStatus);
        var authorizeCount = store.AuthorizeCount;
        var dispatchCount = dispatcher.DispatchCount;
        var resolver = new DelegateResolver([], _ => DurableCommandApprovalResolution.Consumed);

        var result = await ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            resolver,
            dispatcher);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, resolver.CallCount);
        Assert.Equal(authorizeCount, store.AuthorizeCount);
        Assert.Equal(dispatchCount, dispatcher.DispatchCount);
    }

    [Fact]
    public async Task AllowExplicitlyUsesNoApprovalRequirementAndNeverCallsResolver()
    {
        var store = new RecordingStore([]);
        var dispatcher = new RecordingDispatcher([]);
        var resolver = new DelegateResolver([], _ => throw new InvalidOperationException("Resolver must not run."));

        await ExecuteAsync(
            CreateRequest(),
            store,
            HardPolicy([]),
            AuthorizationPolicy([], CommandAuthorizationDisposition.Allow),
            resolver,
            dispatcher);

        Assert.Equal(1, store.AuthorizeCount);
        Assert.False(store.LastApprovalRequirement.IsRequired);
        Assert.Null(store.LastApprovalRequirement.Proof);
        Assert.Equal(0, resolver.CallCount);
    }

    [Theory]
    [MemberData(nameof(CommandArgumentUnicodeBoundaryTests.UnsafeCases), MemberType = typeof(CommandArgumentUnicodeBoundaryTests))]
    public async Task UnicodeIdentity_RejectsCanonicalAliasBeforeJournalAndResolver(int caseId)
    {
        var argument = CommandArgumentUnicodeBoundaryTests.UnsafeArgument(caseId);
        var alias = CommandArgumentUnicodeBoundaryTests.CanonicalAlias(argument);
        var policy = CommandArgumentUnicodeBoundaryTests.CreateRealHardPolicy();
        DurableCommandApprovalBinding? firstBinding = null;
        var firstStore = new RecordingStore([]);
        var canonicalRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with { Arguments = new[] { "build", alias } }
        };
        await Assert.ThrowsAsync<DurableCommandApprovalWaitException>(() => ExecuteAsync(
            canonicalRequest, firstStore, policy,
            AuthorizationPolicy([], CommandAuthorizationDisposition.RequireApproval),
            new DelegateResolver([], binding =>
            {
                firstBinding = binding;
                return DurableCommandApprovalResolution.Missing;
            }), new RecordingDispatcher([])));
        Assert.NotNull(firstBinding);
        Assert.Equal(1, firstStore.PrepareCount);

        var events = new List<string>();
        var store = new RecordingStore(events);
        var dispatcher = new RecordingDispatcher(events);
        DurableCommandApprovalBinding? aliasBinding = null;
        var resolver = new DelegateResolver(events, binding =>
        {
            aliasBinding = binding;
            return DurableCommandApprovalResolution.Missing;
        });
        var environment = new RecordingEnvironmentFingerprintProvider();
        var error = await Record.ExceptionAsync(() => ExecuteAsync(
            canonicalRequest with { Command = canonicalRequest.Command with { Arguments = new[] { "build", argument } } },
            store, policy, AuthorizationPolicy(events, CommandAuthorizationDisposition.RequireApproval),
            resolver, dispatcher, environment));

        // On the vulnerable implementation, the REAL hard policy permits the different text
        // and both durable identity and approval command fingerprint collide before RED fails.
        if (aliasBinding is not null)
        {
            Assert.Equal(firstBinding.CommandFingerprintSha256, aliasBinding.CommandFingerprintSha256);
            Assert.Equal(firstBinding.OperationInputHash, aliasBinding.OperationInputHash);
            Assert.Equal(firstStore.LastDefinition!.OperationId, store.LastDefinition!.OperationId);
        }
        Assert.IsType<UnauthorizedAccessException>(error);
        Assert.Null(aliasBinding);
        Assert.Null(environment.LastCommand);
        Assert.Empty(events);
        Assert.Equal(0, store.PrepareCount);
        Assert.Equal(0, store.AuthorizeCount);
        Assert.Equal(0, resolver.CallCount);
        Assert.Equal(0, dispatcher.DispatchCount);
        Assert.Equal(0, dispatcher.ReconcileCount);
    }

    [Theory]
    [MemberData(nameof(CommandArgumentUnicodeBoundaryTests.UnsafeCases), MemberType = typeof(CommandArgumentUnicodeBoundaryTests))]
    public async Task UnicodeIdentity_CompatibilityPolicyCannotBypassCommonAdmission(int caseId)
    {
        var events = new List<string>();
        var store = new RecordingStore(events);
        var dispatcher = new RecordingDispatcher(events);
        var resolver = new DelegateResolver(events, _ => DurableCommandApprovalResolution.Missing);
        var request = CreateRequest() with
        {
            Command = CreateRequest().Command with { Arguments = new[] { "build", CommandArgumentUnicodeBoundaryTests.UnsafeArgument(caseId) } }
        };

        await Assert.ThrowsAsync<ArgumentException>(() => ExecuteAsync(request, store, HardPolicy(events),
            AuthorizationPolicy(events, CommandAuthorizationDisposition.RequireApproval), resolver, dispatcher));

        Assert.Equal(new[] { "hard" }, events);
        Assert.Equal(0, store.PrepareCount);
        Assert.Equal(0, resolver.CallCount);
        Assert.Equal(0, dispatcher.DispatchCount);
    }

    private static async Task<CommandResult> ExecuteAsync(
        DurableCommandRequest request,
        RecordingStore store,
        ICommandHardPolicyEvaluator hardPolicy,
        ICommandAuthorizationPolicy authorizationPolicy,
        IDurableCommandApprovalResolver resolver,
        RecordingDispatcher dispatcher,
        ICommandExecutionEnvironmentFingerprintProvider? environment = null)
    {
        var accessor = new AgentExecutionLeaseAccessor();
        using var lease = accessor.Push(Lease);
        var executor = new DurableCommandExecutor(
            store,
            accessor,
            environment ?? new RecordingEnvironmentFingerprintProvider(),
            ToolArtifact,
            hardPolicy,
            authorizationPolicy,
            resolver);
        return await executor.ExecuteAsync(request, dispatcher, CancellationToken.None);
    }

    private static DurableCommandRequest CreateRequest(string fileName = "dotnet") => new(
        new DurableOperationContext(
            "approval-flow/node",
            "approval-flow/action",
            "approval-flow-workspace",
            WorkspaceId,
            WorkspaceGeneration),
        new ShellCommand(
            fileName,
            ["build"],
            Directory.GetCurrentDirectory(),
            TimeSpan.FromMinutes(2)),
        new string('a', 64),
        DurableReplayClass.VerifyThenRetry,
        "dotnet-tool/v1");

    private static DelegateHardPolicyEvaluator HardPolicy(
        List<string> events,
        Func<ShellCommand, ShellCommand>? normalize = null) =>
        new(events, command => new CommandHardPolicyEvaluation(
            CommandHardPolicyDisposition.Pass,
            normalize?.Invoke(command) ?? command,
            CommandHardPolicyContract.CurrentSchemaVersion,
            CommandHardPolicyReasonCodes.Passed,
            null,
            new string('1', 64)));

    private static DelegateAuthorizationPolicy AuthorizationPolicy(
        List<string> events,
        CommandAuthorizationDisposition disposition) =>
        new(events, _ => new CommandAuthorizationEvaluation(
            disposition,
            CommandAuthorizationPolicyContract.CurrentSchemaVersion,
            "command-authorization-test-decision",
            new string('2', 64)));

    private static CommandResult SuccessResult() => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        FileName = "dotnet",
        Arguments = "build",
        ExitCode = 0,
        StandardOutput = "ok",
        Duration = TimeSpan.FromMilliseconds(5)
    };

    private static DurableCommandApprovalBinding CopyWithCommandHash(
        DurableCommandApprovalBinding binding,
        string commandHash) =>
        new(
            binding.RequestSchemaVersion,
            binding.CommandFingerprintSchemaVersion,
            commandHash,
            binding.WorkspaceFingerprintSchemaVersion,
            binding.WorkspaceFingerprintSha256,
            binding.HardPolicySchemaVersion,
            binding.HardPolicySha256,
            binding.AuthorizationPolicySchemaVersion,
            binding.AuthorizationPolicySha256,
            binding.ExecutionEnvironmentSchemaVersion,
            binding.ExecutionEnvironmentSha256,
            binding.TargetEnvironmentSchemaVersion,
            binding.TargetEnvironmentSha256,
            binding.ToolArtifactSchemaVersion,
            binding.ToolArtifactSha256,
            binding.OperationInputHash);

    private sealed class DelegateHardPolicyEvaluator(
        List<string> events,
        Func<ShellCommand, CommandHardPolicyEvaluation> evaluate)
        : ICommandHardPolicyEvaluator
    {
        public CommandHardPolicyEvaluation Evaluate(ShellCommand command)
        {
            events.Add("hard");
            return evaluate(command);
        }
    }

    private sealed class DelegateAuthorizationPolicy(
        List<string> events,
        Func<ShellCommand, CommandAuthorizationEvaluation> evaluate)
        : ICommandAuthorizationPolicy
    {
        public CommandAuthorizationEvaluation Evaluate(ShellCommand normalizedCommand)
        {
            events.Add("auth");
            return evaluate(normalizedCommand);
        }
    }

    private sealed class DelegateResolver(
        List<string> events,
        Func<DurableCommandApprovalBinding, DurableCommandApprovalResolution> resolve)
        : IDurableCommandApprovalResolver
    {
        public int CallCount { get; private set; }

        public Task<DurableCommandApprovalResolution> ResolveAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            DurableCommandApprovalBinding expectedBinding,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            events.Add("resolve");
            return Task.FromResult(resolve(expectedBinding));
        }
    }

    private sealed class RecordingEnvironmentFingerprintProvider : ICommandExecutionEnvironmentFingerprintProvider
    {
        public ShellCommand? LastCommand { get; private set; }

        public CommandExecutionEnvironmentFingerprint Compute(
            ShellCommand command,
            string workingDirectoryIdentity)
        {
            LastCommand = command;
            return new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                "host",
                new string('3', 64));
        }

        public CommandTargetEnvironmentFingerprint ComputeTarget() => new(
            CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
            CommandTargetEnvironmentContractProtocol.DescriptorContractId,
            new string('4', 64));
    }

    private sealed class RecordingStore(
        List<string> events,
        DurableOperationStatus initialStatus = DurableOperationStatus.Prepared)
        : IDurableOperationStore
    {
        private DurableOperationSnapshot? snapshot;

        public bool IsDurable => true;
        public int PrepareCount { get; private set; }
        public int AuthorizeCount { get; private set; }
        public DurableOperationDefinition? LastDefinition { get; private set; }
        public DurableCommandApprovalRequirement LastApprovalRequirement { get; private set; }

        public void ForceStatus(DurableOperationStatus status)
        {
            if (snapshot is null) throw new InvalidOperationException("No durable operation has been prepared.");
            snapshot = snapshot with { Status = status };
        }

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            PrepareCount++;
            events.Add("prepare");
            LastDefinition = definition;
            snapshot ??= new DurableOperationSnapshot(
                definition.OperationId,
                lease.RunAttemptId,
                definition.NodeExecutionId,
                definition.NodeKey,
                definition.ActionKey,
                definition.InputHash,
                initialStatus,
                definition.ReplayClass,
                initialStatus == DurableOperationStatus.Prepared ? 0 : 1,
                initialStatus == DurableOperationStatus.Prepared ? null : $"command://{definition.OperationId:N}",
                null,
                null,
                null,
                null,
                null,
                null);
            return Task.FromResult(snapshot);
        }

        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string externalIdentity,
            CancellationToken cancellationToken = default,
            DurableCommandApprovalRequirement approvalRequirement = default)
        {
            AuthorizeCount++;
            events.Add("authorize");
            LastApprovalRequirement = approvalRequirement;
            snapshot = snapshot! with
            {
                Status = DurableOperationStatus.Dispatched,
                DispatchCount = 1,
                ExternalIdentity = externalIdentity
            };
            return Task.FromResult(new DurableDispatchAuthorization(snapshot, true, true));
        }

        public Task<DurableOperationSnapshot> ObserveAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string observationType,
            string receiptJson,
            string receiptHash,
            short receiptSchemaVersion,
            CancellationToken cancellationToken = default)
        {
            snapshot = snapshot! with
            {
                Status = DurableOperationStatus.Observed,
                ReceiptJson = receiptJson,
                ReceiptHash = receiptHash,
                ReceiptSchemaVersion = receiptSchemaVersion
            };
            return Task.FromResult(snapshot);
        }

        public Task<DurableOperationSnapshot> VerifyAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string verificationHash,
            CancellationToken cancellationToken = default)
        {
            snapshot = snapshot! with { Status = DurableOperationStatus.Verified };
            return Task.FromResult(snapshot);
        }

        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            snapshot = snapshot! with
            {
                Status = DurableOperationStatus.ManualRecovery,
                FailureClass = failureClass,
                ErrorCode = errorCode,
                RetryDisposition = "manual"
            };
            return Task.FromResult(snapshot);
        }
    }

    private sealed class RecordingDispatcher(List<string> events) : IDurableCommandDispatcher
    {
        public int DispatchCount { get; private set; }
        public int ReconcileCount { get; private set; }
        public CommandDispatchReconciliation? Reconciliation { get; init; }

        public Task<CommandResult> DispatchAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken)
        {
            DispatchCount++;
            events.Add("dispatch");
            return Task.FromResult(SuccessResult());
        }

        public Task<CommandDispatchReconciliation> ReconcileAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken)
        {
            ReconcileCount++;
            return Task.FromResult(Reconciliation ?? new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.Unsupported,
                ErrorCode = "unsupported"
            });
        }

        public Task CleanupAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
