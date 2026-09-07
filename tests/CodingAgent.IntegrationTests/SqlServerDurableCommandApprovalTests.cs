using System.Data;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerDurableCommandApprovalTests(SqlServerAgentJobStoreDatabase database)
{
    private const string DecisionActorSha256 = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string DecisionIdempotencyKeySha256 = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
    private const string DecisionTicketSha256 = "9999999999999999999999999999999999999999999999999999999999999999";

    [Fact]
    public void StoreSource_UsesOwnershipChainProcedureWithoutDirectApprovalTableAccess()
    {
        var source = File.ReadAllText(FindStoreSource());

        Assert.Contains("EXEC agent.LoadAgentCommandApprovalForDispatch", source, StringComparison.Ordinal);
        Assert.Contains("EXEC agent.AssertNoAgentCommandApprovalForDispatch", source, StringComparison.Ordinal);
        Assert.Contains("EXEC agent.ConsumeAgentCommandApprovalForDispatch", source, StringComparison.Ordinal);
        Assert.DoesNotContain("agent.AgentCommandApprovalRequests", source, StringComparison.Ordinal);
        Assert.DoesNotContain("agent.AgentCommandApprovalEvents", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolverSource_UsesOnlyOwnershipChainProcedureAndSqlModeReplacesFailClosedDefault()
    {
        var resolverSource = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Api", "Journal", "SqlServerDurableCommandApprovalResolver.cs"));
        var programSource = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Program.cs"));

        Assert.Contains("agent.ResolveAgentCommandApproval", resolverSource, StringComparison.Ordinal);
        Assert.DoesNotContain("agent.AgentCommandApprovalRequests", resolverSource, StringComparison.Ordinal);
        Assert.DoesNotContain("agent.AgentCommandApprovalEvents", resolverSource, StringComparison.Ordinal);
        Assert.Contains(
            "Replace(ServiceDescriptor.Singleton<IDurableCommandApprovalResolver>",
            programSource,
            StringComparison.Ordinal);
        Assert.Contains("new SqlServerDurableCommandApprovalResolver(", programSource, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Resolver_MapsEveryStateWithExactBindingAndSqlClock()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var resolver = new SqlServerDurableCommandApprovalResolver(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);

        var missingDefinition = await PrepareAsync("resolver-missing");
        var missingBinding = CreateBinding(missingDefinition);
        await AssertResolutionAsync(
            DurableCommandApprovalResolutionStatus.Missing,
            await resolver.ResolveAsync(foundation.Lease, missingDefinition.OperationId, missingBinding));

        var pendingDefinition = await PrepareAsync("resolver-pending");
        var pendingBinding = CreateBinding(pendingDefinition);
        var pending = await CreatePendingApprovalAsync(
            connectionString,
            foundation.Lease,
            pendingDefinition,
            pendingBinding);
        await AssertResolutionAsync(
            DurableCommandApprovalResolutionStatus.Pending,
            await resolver.ResolveAsync(foundation.Lease, pendingDefinition.OperationId, pendingBinding));

        var grantedDefinition = await PrepareAsync("resolver-granted");
        var grantedBinding = CreateBinding(grantedDefinition);
        var granted = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            grantedDefinition,
            grantedBinding);
        var grantedResolution = await resolver.ResolveAsync(
            foundation.Lease,
            grantedDefinition.OperationId,
            grantedBinding);
        Assert.Equal(DurableCommandApprovalResolutionStatus.Granted, grantedResolution.Status);
        Assert.Equal(granted.Proof, grantedResolution.Proof);

        var deniedDefinition = await PrepareAsync("resolver-denied");
        var deniedBinding = CreateBinding(deniedDefinition);
        var denied = await CreatePendingApprovalAsync(
            connectionString,
            foundation.Lease,
            deniedDefinition,
            deniedBinding);
        await DecidePendingApprovalAsync(
            connectionString,
            foundation.Lease,
            deniedDefinition,
            denied,
            DurableCommandApprovalStatus.Denied);
        await AssertResolutionAsync(
            DurableCommandApprovalResolutionStatus.Denied,
            await resolver.ResolveAsync(foundation.Lease, deniedDefinition.OperationId, deniedBinding));

        var expiredDefinition = await PrepareAsync("resolver-expired");
        var expiredBinding = CreateBinding(expiredDefinition);
        var expired = await CreatePendingApprovalAsync(
            connectionString,
            foundation.Lease,
            expiredDefinition,
            expiredBinding);
        await ExecuteAsync(
            connectionString,
            """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE agent.AgentCommandApprovalRequests
            SET RequestedAt = DATEADD(minute, -2, @Now),
                ExpiresAt = DATEADD(minute, -1, @Now),
                UpdatedAt = @Now
            WHERE ApprovalId = @ApprovalId AND Status = 0;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = expired.ApprovalId });
        await AssertResolutionAsync(
            DurableCommandApprovalResolutionStatus.Expired,
            await resolver.ResolveAsync(foundation.Lease, expiredDefinition.OperationId, expiredBinding));

        var consumedDefinition = await PrepareAsync("resolver-consumed");
        var consumedBinding = CreateBinding(consumedDefinition);
        var consumed = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            consumedDefinition,
            consumedBinding);
        await ExecuteAsync(
            connectionString,
            """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE agent.AgentCommandApprovalRequests
            SET Status = 4,
                ConsumedAt = @Now,
                ConsumedLeaseOwner = @LeaseOwner,
                ConsumedFencingToken = @FencingToken,
                ConsumedDispatchCount = 1,
                UpdatedAt = @Now
            WHERE ApprovalId = @ApprovalId AND Status = 1 AND ExpiresAt > @Now;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = consumed.Proof.ApprovalId },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 400) { Value = foundation.Lease.LeaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = foundation.Lease.FencingToken });
        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            resolver.ResolveAsync(foundation.Lease, consumedDefinition.OperationId, consumedBinding));

        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            resolver.ResolveAsync(
                foundation.Lease,
                pendingDefinition.OperationId,
                CreateBinding(pendingDefinition, commandFingerprintSha256: new string('8', 64))));

        async Task<DurableOperationDefinition> PrepareAsync(string identity)
        {
            var definition = CreateDefinition(foundation.Lease.RunAttemptId, identity);
            await store.GetOrPrepareAsync(foundation.Lease, definition);
            return definition;
        }

        static Task AssertResolutionAsync(
            DurableCommandApprovalResolutionStatus expected,
            DurableCommandApprovalResolution actual)
        {
            Assert.Equal(expected, actual.Status);
            Assert.Null(actual.Proof);
            return Task.CompletedTask;
        }
    }

    [SqlServerConfiguredFact]
    public async Task Resolver_RejectsStaleAndCrossScopeOwnershipChains()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "resolver-ownership");
        await new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity)
            .GetOrPrepareAsync(foundation.Lease, definition);
        var binding = CreateBinding(definition);
        var resolver = new SqlServerDurableCommandApprovalResolver(connectionString);

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() => resolver.ResolveAsync(
            foundation.Lease with { FencingToken = foundation.Lease.FencingToken + 1 },
            definition.OperationId,
            binding));
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() => resolver.ResolveAsync(
            foundation.Lease with { JobId = Guid.NewGuid() },
            definition.OperationId,
            binding));
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() => resolver.ResolveAsync(
            foundation.Lease with { RunId = Guid.NewGuid() },
            definition.OperationId,
            binding));
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() => resolver.ResolveAsync(
            foundation.Lease,
            Guid.NewGuid(),
            binding));
    }
    [SqlServerConfiguredFact]
    public async Task Resolver_RecoversConsumedApprovalAcrossJobLeaseTakeoverAndLaterWriters()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var resolver = new SqlServerDurableCommandApprovalResolver(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "resolver-takeover");
        var binding = CreateBinding(definition);
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        var granted = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            definition,
            binding);
        await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:resolver-takeover",
            approvalRequirement: DurableCommandApprovalRequirement.Required(granted.Proof));

        var takeoverLease = foundation.Lease with
        {
            LeaseOwner = "approval-worker-2",
            FencingToken = foundation.Lease.FencingToken + 1
        };
        await TakeOverJobLeaseAsync(connectionString, takeoverLease);

        Assert.Equal(foundation.Lease.LeaseOwner, await ScalarAsync<string>(
            connectionString,
            $"SELECT LeaseOwner FROM agent.AgentRunAttempts WHERE RunAttemptId = '{foundation.Lease.RunAttemptId}';"));
        Assert.Equal(foundation.Lease.FencingToken, await ScalarAsync<long>(
            connectionString,
            $"SELECT FencingToken FROM agent.AgentRunAttempts WHERE RunAttemptId = '{foundation.Lease.RunAttemptId}';"));
        Assert.Equal(foundation.Lease.FencingToken, await ScalarAsync<long>(
            connectionString,
            $"SELECT LastFencingToken FROM agent.AgentNodeExecutions WHERE NodeExecutionId = '{definition.NodeExecutionId}';"));

        var dispatched = await resolver.ResolveAsync(takeoverLease, definition.OperationId, binding);
        Assert.Equal(DurableCommandApprovalResolutionStatus.Consumed, dispatched.Status);
        Assert.Null(dispatched.Proof);

        const string receipt = "{\"exitCode\":0,\"stdout\":\"takeover-ok\"}";
        var receiptHash = Hash(receipt);
        await store.ObserveAsync(
            takeoverLease,
            definition.OperationId,
            "command.result",
            receipt,
            receiptHash,
            1);
        Assert.Equal(
            DurableCommandApprovalResolutionStatus.Consumed,
            (await resolver.ResolveAsync(takeoverLease, definition.OperationId, binding)).Status);

        await store.VerifyAsync(takeoverLease, definition.OperationId, receiptHash);
        Assert.Equal(
            DurableCommandApprovalResolutionStatus.Consumed,
            (await resolver.ResolveAsync(takeoverLease, definition.OperationId, binding)).Status);
        Assert.Equal(takeoverLease.LeaseOwner, await ScalarAsync<string>(
            connectionString,
            $"SELECT LastLeaseOwner FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(takeoverLease.FencingToken, await ScalarAsync<long>(
            connectionString,
            $"SELECT LastFencingToken FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(foundation.Lease.LeaseOwner, await ScalarAsync<string>(
            connectionString,
            $"SELECT WorkerId FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}' AND OperationSequence = 2;"));
        Assert.Equal(foundation.Lease.FencingToken, await ScalarAsync<long>(
            connectionString,
            $"SELECT FencingToken FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}' AND OperationSequence = 2;"));
    }

    [SqlServerConfiguredFact]
    public async Task Resolver_FailsClosedForCorruptedPostDispatchApprovalLifecycle()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var resolver = new SqlServerDurableCommandApprovalResolver(connectionString);

        var grantedState = await DispatchApprovedAsync("corrupt-granted");
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentCommandApprovalRequests
            SET Status = 1,
                ConsumedAt = NULL,
                ConsumedLeaseOwner = NULL,
                ConsumedFencingToken = NULL,
                ConsumedDispatchCount = NULL
            WHERE ApprovalId = @ApprovalId;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = grantedState.ApprovalId });
        await AssertCorruptAsync(grantedState);

        var missingState = await DispatchApprovedAsync("corrupt-missing");
        await ExecuteAsync(
            connectionString,
            """
            DELETE FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;
            DELETE FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = missingState.ApprovalId });
        await AssertCorruptAsync(missingState);

        var consumedIdentityState = await DispatchApprovedAsync("corrupt-consumed-identity");
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentCommandApprovalRequests
            SET ConsumedLeaseOwner = N'corrupt-consumed-worker'
            WHERE ApprovalId = @ApprovalId;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = consumedIdentityState.ApprovalId });
        await AssertCorruptAsync(consumedIdentityState);

        var consumedEventState = await DispatchApprovedAsync("corrupt-consumed-event");
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentCommandApprovalEvents
            SET LeaseOwner = N'corrupt-consumed-event-worker'
            WHERE ApprovalId = @ApprovalId AND ApprovalSequence = 3;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = consumedEventState.ApprovalId });
        await AssertCorruptAsync(consumedEventState);

        var operationWriterState = await DispatchApprovedAsync("corrupt-operation-writer");
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentActionOperations
            SET LastLeaseOwner = N'corrupt-operation-worker',
                LastFencingToken = LastFencingToken + 10
            WHERE OperationId = @OperationId;
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationWriterState.OperationId });
        await AssertCorruptAsync(operationWriterState);

        var dispatchEventState = await DispatchApprovedAsync("corrupt-dispatch-event");
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentActionOperationEvents
            SET WorkerId = N'corrupt-dispatch-worker'
            WHERE OperationId = @OperationId AND OperationSequence = 2;
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = dispatchEventState.OperationId });
        await AssertCorruptAsync(dispatchEventState);

        async Task<ResolverState> DispatchApprovedAsync(string identity)
        {
            var definition = CreateDefinition(foundation.Lease.RunAttemptId, identity);
            var binding = CreateBinding(definition);
            await store.GetOrPrepareAsync(foundation.Lease, definition);
            var granted = await CreateGrantedApprovalAsync(
                connectionString,
                foundation.Lease,
                definition,
                binding);
            await store.AuthorizeDispatchAsync(
                foundation.Lease,
                definition.OperationId,
                "process:" + identity,
                approvalRequirement: DurableCommandApprovalRequirement.Required(granted.Proof));
            Assert.Equal(
                DurableCommandApprovalResolutionStatus.Consumed,
                (await resolver.ResolveAsync(foundation.Lease, definition.OperationId, binding)).Status);
            return new ResolverState(definition.OperationId, granted.Proof.ApprovalId, binding);
        }

        Task AssertCorruptAsync(ResolverState state) =>
            Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                resolver.ResolveAsync(foundation.Lease, state.OperationId, state.Binding));
    }

    [SqlServerConfiguredFact]
    public async Task PreparedCommands_AfterJobOnlyTakeoverDispatchWithTheCurrentFence()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var initialStore = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var approvedDefinition = CreateDefinition(foundation.Lease.RunAttemptId, "prepared-approved-takeover");
        var unapprovedDefinition = CreateDefinition(foundation.Lease.RunAttemptId, "prepared-unapproved-takeover");
        await initialStore.GetOrPrepareAsync(foundation.Lease, approvedDefinition);
        await initialStore.GetOrPrepareAsync(foundation.Lease, unapprovedDefinition);
        var binding = CreateBinding(approvedDefinition);
        var granted = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            approvedDefinition,
            binding);

        var takeoverLease = foundation.Lease with
        {
            LeaseOwner = "approval-worker-2",
            FencingToken = foundation.Lease.FencingToken + 1
        };
        await TakeOverJobLeaseAsync(connectionString, takeoverLease);
        var takeoverStore = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var resolver = new SqlServerDurableCommandApprovalResolver(connectionString);

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            initialStore.AuthorizeDispatchAsync(
                foundation.Lease,
                approvedDefinition.OperationId,
                "process:prepared-approved-takeover",
                approvalRequirement: DurableCommandApprovalRequirement.Required(granted.Proof)));
        Assert.Equal(
            DurableCommandApprovalResolutionStatus.Granted,
            (await resolver.ResolveAsync(takeoverLease, approvedDefinition.OperationId, binding)).Status);
        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            takeoverStore.AuthorizeDispatchAsync(
                takeoverLease,
                approvedDefinition.OperationId,
                "process:prepared-approved-takeover",
                approvalRequirement: DurableCommandApprovalRequirement.NoApprovalRequired));
        await AssertPreparedAndGrantedAsync(
            connectionString,
            approvedDefinition.OperationId,
            granted.Proof.ApprovalId);

        var approved = await takeoverStore.AuthorizeDispatchAsync(
            takeoverLease,
            approvedDefinition.OperationId,
            "process:prepared-approved-takeover",
            approvalRequirement: DurableCommandApprovalRequirement.Required(granted.Proof));
        Assert.True(approved.DispatchGranted);
        Assert.True(approved.DispatchOwnedByCurrentLease);
        await AssertConsumedStateAsync(connectionString, takeoverLease, approvedDefinition, granted);

        var unapproved = await takeoverStore.AuthorizeDispatchAsync(
            takeoverLease,
            unapprovedDefinition.OperationId,
            "process:prepared-unapproved-takeover");
        Assert.True(unapproved.DispatchGranted);
        Assert.True(unapproved.DispatchOwnedByCurrentLease);
        Assert.Equal(takeoverLease.LeaseOwner, await ScalarAsync<string>(
            connectionString,
            $"SELECT LastLeaseOwner FROM agent.AgentActionOperations WHERE OperationId = '{unapprovedDefinition.OperationId}';"));
        Assert.Equal(takeoverLease.FencingToken, await ScalarAsync<long>(
            connectionString,
            $"SELECT LastFencingToken FROM agent.AgentActionOperations WHERE OperationId = '{unapprovedDefinition.OperationId}';"));

        Assert.Equal(foundation.Lease.LeaseOwner, await ScalarAsync<string>(
            connectionString,
            $"SELECT LeaseOwner FROM agent.AgentRunAttempts WHERE RunAttemptId = '{foundation.Lease.RunAttemptId}';"));
        Assert.Equal(foundation.Lease.FencingToken, await ScalarAsync<long>(
            connectionString,
            $"SELECT FencingToken FROM agent.AgentRunAttempts WHERE RunAttemptId = '{foundation.Lease.RunAttemptId}';"));
    }

    [SqlServerConfiguredFact]
    public async Task ExactApproval_IsConsumedAndDispatchedExactlyOnce()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "approval-single");
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        var granted = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            definition,
            CreateBinding(definition));

        var authorization = await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:approval-single",
            approvalRequirement: DurableCommandApprovalRequirement.Required(granted.Proof));

        Assert.True(authorization.DispatchGranted);
        Assert.True(authorization.DispatchOwnedByCurrentLease);
        Assert.Equal(DurableOperationStatus.Dispatched, authorization.Snapshot.Status);
        Assert.Equal(1, authorization.Snapshot.DispatchCount);
        await AssertConsumedStateAsync(connectionString, foundation.Lease, definition, granted);

        var duplicate = await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:approval-single",
            approvalRequirement: DurableCommandApprovalRequirement.Required(granted.Proof));

        Assert.False(duplicate.DispatchGranted);
        Assert.True(duplicate.DispatchOwnedByCurrentLease);
        Assert.Equal(3, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = '{granted.Proof.ApprovalId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}' AND EventType = N'Dispatched';"));
    }

    [SqlServerConfiguredFact]
    public async Task DispatchUpdateFailure_RollsBackApprovalConsumptionAndLeavesCapabilityReusable()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "approval-dispatch-rollback");
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        var granted = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            definition,
            CreateBinding(definition));

        await ExecuteAsync(
            connectionString,
            $"""
            CREATE TRIGGER agent.TR_AgentActionOperations_RejectApprovalDispatchAtomicityTest
            ON agent.AgentActionOperations
            AFTER UPDATE
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS
                (
                    SELECT 1
                    FROM inserted AS currentRow
                    INNER JOIN deleted AS previousRow
                        ON previousRow.OperationId = currentRow.OperationId
                    WHERE previousRow.Status = {(byte)DurableOperationStatus.Prepared}
                      AND previousRow.DispatchCount = 0
                      AND currentRow.Status = {(byte)DurableOperationStatus.Dispatched}
                      AND currentRow.DispatchCount = 1
                )
                BEGIN
                    THROW 51971, 'Injected operation dispatch failure for approval atomicity test.', 1;
                END;
            END;
            """);

        var exception = await Assert.ThrowsAsync<SqlException>(() => store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:approval-dispatch-rollback",
            approvalRequirement: DurableCommandApprovalRequirement.Required(granted.Proof)));

        Assert.Equal(51971, exception.Number);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentCommandApprovalRequests
            WHERE ApprovalId = '{granted.Proof.ApprovalId}'
              AND Status = {(byte)DurableCommandApprovalStatus.Granted}
              AND ConsumedAt IS NULL
              AND ConsumedLeaseOwner IS NULL
              AND ConsumedFencingToken IS NULL
              AND ConsumedDispatchCount IS NULL;
            """));
        Assert.Equal(2, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = '{granted.Proof.ApprovalId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{definition.OperationId}'
              AND Status = {(byte)DurableOperationStatus.Prepared}
              AND DispatchCount = 0
              AND ExternalIdentity IS NULL
              AND DispatchedAt IS NULL;
            """));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperationEvents
            WHERE OperationId = '{definition.OperationId}'
              AND EventType = N'Dispatched';
            """));

        await ExecuteAsync(
            connectionString,
            "DROP TRIGGER agent.TR_AgentActionOperations_RejectApprovalDispatchAtomicityTest;");

        var retry = await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:approval-dispatch-rollback",
            approvalRequirement: DurableCommandApprovalRequirement.Required(granted.Proof));

        Assert.True(retry.DispatchGranted);
        Assert.True(retry.DispatchOwnedByCurrentLease);
        await AssertConsumedStateAsync(connectionString, foundation.Lease, definition, granted);
    }

    [SqlServerConfiguredFact]
    public async Task ConcurrentExactApproval_AllowsOnlyOneDispatchGrantAndOneConsume()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "approval-concurrent");
        var preparer = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        await preparer.GetOrPrepareAsync(foundation.Lease, definition);
        var granted = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            definition,
            CreateBinding(definition));
        var requirement = DurableCommandApprovalRequirement.Required(granted.Proof);
        var first = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var second = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);

        var authorizations = await Task.WhenAll(
            first.AuthorizeDispatchAsync(
                foundation.Lease,
                definition.OperationId,
                "process:approval-concurrent",
                approvalRequirement: requirement),
            second.AuthorizeDispatchAsync(
                foundation.Lease,
                definition.OperationId,
                "process:approval-concurrent",
                approvalRequirement: requirement));

        Assert.Single(authorizations, authorization => authorization.DispatchGranted);
        Assert.Single(authorizations, authorization => !authorization.DispatchGranted);
        await AssertConsumedStateAsync(connectionString, foundation.Lease, definition, granted);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = '{granted.Proof.ApprovalId}' AND EventType = N'Consumed';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}' AND EventType = N'Dispatched';"));
    }

    [SqlServerConfiguredFact]
    public async Task ExactApprovalMismatchExpiryAndStaleFence_AllFailClosedWithoutStateChange()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);

        await AssertRejectedCaseAsync("missing-proof", requirementFactory: granted => DurableCommandApprovalRequirement.NoApprovalRequired);
        await AssertRejectedCaseAsync("wrong-command", bindingFactory: definition => CreateBinding(
            definition,
            commandFingerprintSha256: Hash("wrong-command")));
        await AssertRejectedCaseAsync("wrong-workspace", bindingFactory: definition => CreateBinding(
            definition,
            workspaceFingerprintSha256: Hash("wrong-workspace")));
        await AssertRejectedCaseAsync("wrong-hard-policy", bindingFactory: definition => CreateBinding(
            definition,
            hardPolicySha256: Hash("wrong-hard-policy")));
        await AssertRejectedCaseAsync("wrong-auth-policy", bindingFactory: definition => CreateBinding(
            definition,
            authorizationPolicySha256: Hash("wrong-auth-policy")));
        await AssertRejectedCaseAsync("wrong-input", bindingFactory: definition => CreateBinding(
            definition,
            operationInputHash: Hash("wrong-input")));
        await AssertRejectedCaseAsync("wrong-execution-env", bindingFactory: definition => CreateBinding(
            definition,
            executionEnvironmentSha256: Hash("wrong-execution-env")));
        await AssertRejectedCaseAsync("wrong-target-env", bindingFactory: definition => CreateBinding(
            definition,
            targetEnvironmentSha256: Hash("wrong-target-env")));
        await AssertRejectedCaseAsync("wrong-tool", bindingFactory: definition => CreateBinding(
            definition,
            toolArtifactSha256: Hash("wrong-tool")));
        await AssertRejectedCaseAsync(
            "stale-fence",
            leaseFactory: lease => lease with { FencingToken = lease.FencingToken + 1 },
            expectLeaseRejection: true);

        var sourceDefinition = CreateDefinition(foundation.Lease.RunAttemptId, "wrong-operation-source");
        var targetDefinition = CreateDefinition(foundation.Lease.RunAttemptId, "wrong-operation-target");
        var sourceStore = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        await sourceStore.GetOrPrepareAsync(foundation.Lease, sourceDefinition);
        await sourceStore.GetOrPrepareAsync(foundation.Lease, targetDefinition);
        var sourceGranted = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            sourceDefinition,
            CreateBinding(sourceDefinition));
        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            sourceStore.AuthorizeDispatchAsync(
                foundation.Lease,
                targetDefinition.OperationId,
                "process:wrong-operation",
                approvalRequirement: DurableCommandApprovalRequirement.Required(sourceGranted.Proof)));
        await AssertPreparedAndGrantedAsync(
            connectionString,
            targetDefinition.OperationId,
            sourceGranted.Proof.ApprovalId);

        var expiredDefinition = CreateDefinition(foundation.Lease.RunAttemptId, "expired");
        var expiredStore = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        await expiredStore.GetOrPrepareAsync(foundation.Lease, expiredDefinition);
        var expired = await CreateGrantedApprovalAsync(
            connectionString,
            foundation.Lease,
            expiredDefinition,
            CreateBinding(expiredDefinition),
            expiresAt: DateTimeOffset.UtcNow.AddSeconds(1));
        await Task.Delay(TimeSpan.FromMilliseconds(1400));
        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            expiredStore.AuthorizeDispatchAsync(
                foundation.Lease,
                expiredDefinition.OperationId,
                "process:expired",
                approvalRequirement: DurableCommandApprovalRequirement.Required(expired.Proof)));
        await AssertPreparedAndGrantedAsync(
            connectionString,
            expiredDefinition.OperationId,
            expired.Proof.ApprovalId);

        async Task AssertRejectedCaseAsync(
            string identity,
            Func<DurableOperationDefinition, DurableCommandApprovalBinding>? bindingFactory = null,
            Func<GrantedApproval, DurableCommandApprovalRequirement>? requirementFactory = null,
            Func<AgentJournalExecutionLease, AgentJournalExecutionLease>? leaseFactory = null,
            bool expectLeaseRejection = false)
        {
            var definition = CreateDefinition(foundation.Lease.RunAttemptId, identity);
            var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
            await store.GetOrPrepareAsync(foundation.Lease, definition);
            var persistedBinding = CreateBinding(definition);
            var granted = await CreateGrantedApprovalAsync(
                connectionString,
                foundation.Lease,
                definition,
                persistedBinding);
            var proof = new DurableCommandApprovalProof(
                granted.Proof.ApprovalId,
                bindingFactory?.Invoke(definition) ?? persistedBinding);
            var requirement = requirementFactory?.Invoke(granted) ?? DurableCommandApprovalRequirement.Required(proof);
            var lease = leaseFactory?.Invoke(foundation.Lease) ?? foundation.Lease;

            if (expectLeaseRejection)
            {
                await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
                    store.AuthorizeDispatchAsync(
                        lease,
                        definition.OperationId,
                        "process:" + identity,
                        approvalRequirement: requirement));
            }
            else
            {
                await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                    store.AuthorizeDispatchAsync(
                        lease,
                        definition.OperationId,
                        "process:" + identity,
                        approvalRequirement: requirement));
            }
            await AssertPreparedAndGrantedAsync(
                connectionString,
                definition.OperationId,
                granted.Proof.ApprovalId);
        }
    }

    private Task<string> CreateSchemaDatabaseAsync() =>
        database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));

    private static async Task<Foundation> CreateFoundationAsync(string connectionString)
    {
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        var journalLease = new ActionJournalLease(
            jobId,
            "approval-worker-1",
            1,
            "worker/v1",
            "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, journalLease);
        await repository.PrepareRunAttemptAsync(
            journalLease,
            new RunAttemptDefinition(
                runAttemptId,
                1,
                runId,
                Hash("approval-run:" + runId),
                journalLease.OrchestratorVersion,
                journalLease.WorkerVersion,
                WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
                WriterArtifactSha256: TestWriterArtifactIdentity.Sha256));

        return new Foundation(
            new AgentJournalExecutionLease(
                jobId,
                runId,
                runAttemptId,
                1,
                journalLease.LeaseOwner,
                journalLease.FencingToken,
                journalLease.WorkerVersion,
                journalLease.OrchestratorVersion,
                1));
    }

    private static DurableOperationDefinition CreateDefinition(Guid runAttemptId, string identity)
    {
        var nodeKey = "workflow/approval/" + identity;
        const string actionKey = "command/execute";
        const string actionType = "process/command";
        var inputHash = Hash("approval-operation:" + identity);
        return new DurableOperationDefinition(
            OperationIdentity.CreateOperationId(runAttemptId, nodeKey, actionKey, actionType, inputHash),
            OperationIdentity.CreateNodeExecutionId(runAttemptId, nodeKey),
            nodeKey,
            Hash("approval-node:" + identity),
            "command.node",
            "command-node/v1",
            1,
            actionKey,
            actionType,
            DurableReplayClass.VerifyThenRetry,
            inputHash,
            "command-handler/v1",
            1,
            1,
            CreateCommandExecutionContract());
    }

    private static DurableCommandExecutionContract CreateCommandExecutionContract() =>
        DurableCommandExecutionContractProtocol.Create(
            new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                DurableCommandExecutionContractProtocol.DockerBackend,
                new string('5', 64)),
            new CommandTargetEnvironmentFingerprint(
                CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
                CommandTargetEnvironmentContractProtocol.DescriptorContractId,
                new string('6', 64)),
            "command-handler/v1",
            new AgentWriterArtifactIdentity(
                AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
                new string('7', 64)));

    private static DurableCommandApprovalBinding CreateBinding(
        DurableOperationDefinition definition,
        string? commandFingerprintSha256 = null,
        string? workspaceFingerprintSha256 = null,
        string? hardPolicySha256 = null,
        string? authorizationPolicySha256 = null,
        string? executionEnvironmentSha256 = null,
        string? targetEnvironmentSha256 = null,
        string? toolArtifactSha256 = null,
        string? operationInputHash = null)
    {
        var contract = definition.CommandExecutionContract!;
        return new DurableCommandApprovalBinding(
            DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion,
            1,
            commandFingerprintSha256 ?? new string('1', 64),
            1,
            workspaceFingerprintSha256 ?? new string('2', 64),
            1,
            hardPolicySha256 ?? new string('3', 64),
            1,
            authorizationPolicySha256 ?? new string('4', 64),
            contract.EnvironmentSchemaVersion,
            executionEnvironmentSha256 ?? contract.EnvironmentSha256,
            contract.TargetEnvironmentSchemaVersion!.Value,
            targetEnvironmentSha256 ?? contract.TargetEnvironmentSha256!,
            contract.ToolArtifactSchemaVersion!.Value,
            toolArtifactSha256 ?? contract.ToolArtifactSha256!,
            operationInputHash ?? definition.InputHash);
    }

    private static async Task<PendingApproval> CreatePendingApprovalAsync(
        string connectionString,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        DurableCommandApprovalBinding binding,
        DateTimeOffset? expiresAt = null)
    {
        var approvalId = Guid.NewGuid();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var create = connection.CreateCommand();
        create.CommandType = CommandType.StoredProcedure;
        create.CommandText = "agent.CreateAgentCommandApprovalRequest";
        AddApprovalScope(create, lease, definition, approvalId);
        create.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 400) { Value = lease.LeaseOwner });
        create.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
        create.Parameters.Add(new SqlParameter("@ExpiresAt", SqlDbType.DateTimeOffset)
        {
            Value = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(2)
        });
        AddBinding(create, binding);
        create.Parameters.Add(new SqlParameter("@RequestReasonCode", SqlDbType.NVarChar, 256)
        {
            Value = "approval.test.requested"
        });
        create.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128)
        {
            Value = new string('a', 64)
        });
        create.Parameters.Add(new SqlParameter("@IdempotencyKeySha256", SqlDbType.VarChar, 128)
        {
            Value = new string('b', 64)
        });
        create.Parameters.Add(new SqlParameter("@TicketSha256", SqlDbType.VarChar, 128)
        {
            Value = new string('c', 64)
        });
        await using var reader = await create.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var updatedAt = reader.GetDateTimeOffset(5);
        Assert.False(await reader.ReadAsync());
        return new PendingApproval(approvalId, binding, updatedAt);
    }

    private static async Task DecidePendingApprovalAsync(
        string connectionString,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        PendingApproval pending,
        DurableCommandApprovalStatus decisionStatus)
    {
        if (decisionStatus is not (DurableCommandApprovalStatus.Granted or DurableCommandApprovalStatus.Denied))
            throw new ArgumentOutOfRangeException(nameof(decisionStatus));

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var decide = connection.CreateCommand();
        decide.CommandType = CommandType.StoredProcedure;
        decide.CommandText = "agent.DecideAgentCommandApprovalRequest";
        AddApprovalScope(decide, lease, definition, pending.ApprovalId);
        decide.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt)
        {
            Value = (byte)DurableCommandApprovalStatus.Pending
        });
        decide.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
        {
            Value = pending.UpdatedAt
        });
        decide.Parameters.Add(new SqlParameter("@DecisionStatus", SqlDbType.TinyInt)
        {
            Value = (byte)decisionStatus
        });
        decide.Parameters.Add(new SqlParameter("@DecisionReasonCode", SqlDbType.NVarChar, 256)
        {
            Value = decisionStatus == DurableCommandApprovalStatus.Granted
                ? "approval.test.granted"
                : "approval.test.denied"
        });
        decide.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128)
        {
            Value = DecisionActorSha256
        });
        decide.Parameters.Add(new SqlParameter("@IdempotencyKeySha256", SqlDbType.VarChar, 128)
        {
            Value = DecisionIdempotencyKeySha256
        });
        decide.Parameters.Add(new SqlParameter("@TicketSha256", SqlDbType.VarChar, 128)
        {
            Value = DecisionTicketSha256
        });
        await decide.ExecuteNonQueryAsync();
    }
    private static async Task<GrantedApproval> CreateGrantedApprovalAsync(
        string connectionString,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        DurableCommandApprovalBinding binding,
        DateTimeOffset? expiresAt = null)
    {
        var approvalId = Guid.NewGuid();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        DateTimeOffset pendingUpdatedAt;
        await using (var create = connection.CreateCommand())
        {
            create.CommandType = CommandType.StoredProcedure;
            create.CommandText = "agent.CreateAgentCommandApprovalRequest";
            AddApprovalScope(create, lease, definition, approvalId);
            create.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 400) { Value = lease.LeaseOwner });
            create.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });
            create.Parameters.Add(new SqlParameter("@ExpiresAt", SqlDbType.DateTimeOffset)
            {
                Value = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(2)
            });
            AddBinding(create, binding);
            create.Parameters.Add(new SqlParameter("@RequestReasonCode", SqlDbType.NVarChar, 256)
            {
                Value = "approval.test.requested"
            });
            create.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128)
            {
                Value = new string('a', 64)
            });
            create.Parameters.Add(new SqlParameter("@IdempotencyKeySha256", SqlDbType.VarChar, 128)
            {
                Value = new string('b', 64)
            });
            create.Parameters.Add(new SqlParameter("@TicketSha256", SqlDbType.VarChar, 128)
            {
                Value = new string('c', 64)
            });
            await using var reader = await create.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            pendingUpdatedAt = reader.GetDateTimeOffset(5);
            Assert.False(await reader.ReadAsync());
        }

        await using (var decide = connection.CreateCommand())
        {
            decide.CommandType = CommandType.StoredProcedure;
            decide.CommandText = "agent.DecideAgentCommandApprovalRequest";
            AddApprovalScope(decide, lease, definition, approvalId);
            decide.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt)
            {
                Value = (byte)DurableCommandApprovalStatus.Pending
            });
            decide.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
            {
                Value = pendingUpdatedAt
            });
            decide.Parameters.Add(new SqlParameter("@DecisionStatus", SqlDbType.TinyInt)
            {
                Value = (byte)DurableCommandApprovalStatus.Granted
            });
            decide.Parameters.Add(new SqlParameter("@DecisionReasonCode", SqlDbType.NVarChar, 256)
            {
                Value = "approval.test.granted"
            });
            decide.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128)
            {
                Value = DecisionActorSha256
            });
            decide.Parameters.Add(new SqlParameter("@IdempotencyKeySha256", SqlDbType.VarChar, 128)
            {
                Value = DecisionIdempotencyKeySha256
            });
            decide.Parameters.Add(new SqlParameter("@TicketSha256", SqlDbType.VarChar, 128)
            {
                Value = DecisionTicketSha256
            });
            await decide.ExecuteNonQueryAsync();
        }

        return new GrantedApproval(new DurableCommandApprovalProof(approvalId, binding));
    }

    private static void AddApprovalScope(
        SqlCommand command,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        Guid approvalId)
    {
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = approvalId });
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = lease.RunId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = lease.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = definition.NodeExecutionId });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId });
    }

    private static void AddBinding(SqlCommand command, DurableCommandApprovalBinding binding)
    {
        command.Parameters.Add(new SqlParameter("@RequestSchemaVersion", SqlDbType.SmallInt) { Value = binding.RequestSchemaVersion });
        command.Parameters.Add(new SqlParameter("@CommandFingerprintSchemaVersion", SqlDbType.SmallInt) { Value = binding.CommandFingerprintSchemaVersion });
        command.Parameters.Add(new SqlParameter("@CommandFingerprintSha256", SqlDbType.VarChar, 128) { Value = binding.CommandFingerprintSha256 });
        command.Parameters.Add(new SqlParameter("@WorkspaceFingerprintSchemaVersion", SqlDbType.SmallInt) { Value = binding.WorkspaceFingerprintSchemaVersion });
        command.Parameters.Add(new SqlParameter("@WorkspaceFingerprintSha256", SqlDbType.VarChar, 128) { Value = binding.WorkspaceFingerprintSha256 });
        command.Parameters.Add(new SqlParameter("@HardPolicySchemaVersion", SqlDbType.SmallInt) { Value = binding.HardPolicySchemaVersion });
        command.Parameters.Add(new SqlParameter("@HardPolicySha256", SqlDbType.VarChar, 128) { Value = binding.HardPolicySha256 });
        command.Parameters.Add(new SqlParameter("@AuthorizationPolicySchemaVersion", SqlDbType.SmallInt) { Value = binding.AuthorizationPolicySchemaVersion });
        command.Parameters.Add(new SqlParameter("@AuthorizationPolicySha256", SqlDbType.VarChar, 128) { Value = binding.AuthorizationPolicySha256 });
        command.Parameters.Add(new SqlParameter("@ExecutionEnvironmentSchemaVersion", SqlDbType.SmallInt) { Value = binding.ExecutionEnvironmentSchemaVersion });
        command.Parameters.Add(new SqlParameter("@ExecutionEnvironmentSha256", SqlDbType.VarChar, 128) { Value = binding.ExecutionEnvironmentSha256 });
        command.Parameters.Add(new SqlParameter("@TargetEnvironmentSchemaVersion", SqlDbType.SmallInt) { Value = binding.TargetEnvironmentSchemaVersion });
        command.Parameters.Add(new SqlParameter("@TargetEnvironmentSha256", SqlDbType.VarChar, 128) { Value = binding.TargetEnvironmentSha256 });
        command.Parameters.Add(new SqlParameter("@ToolArtifactSchemaVersion", SqlDbType.SmallInt) { Value = binding.ToolArtifactSchemaVersion });
        command.Parameters.Add(new SqlParameter("@ToolArtifactSha256", SqlDbType.VarChar, 128) { Value = binding.ToolArtifactSha256 });
        command.Parameters.Add(new SqlParameter("@OperationInputHash", SqlDbType.VarChar, 128) { Value = binding.OperationInputHash });
    }

    private static async Task AssertConsumedStateAsync(
        string connectionString,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        GrantedApproval granted)
    {
        Assert.Equal((byte)DurableOperationStatus.Dispatched, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT DispatchCount FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal((byte)DurableCommandApprovalStatus.Consumed, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = '{granted.Proof.ApprovalId}';"));

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ApprovalSequence, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
                   EventType, FromStatus, ToStatus, ReasonCode, Actor,
                   DecisionTicketHash, DecisionIdempotencyKeyHash,
                   LeaseOwner, FencingToken, WorkerVersion
            FROM agent.AgentCommandApprovalEvents
            WHERE ApprovalId = @ApprovalId AND ApprovalSequence = 3;
            """;
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
        {
            Value = granted.Proof.ApprovalId
        });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(3, reader.GetInt32(0));
        Assert.Equal(lease.JobId, reader.GetGuid(1));
        Assert.Equal(lease.RunId, reader.GetGuid(2));
        Assert.Equal(lease.RunAttemptId, reader.GetGuid(3));
        Assert.Equal(definition.NodeExecutionId, reader.GetGuid(4));
        Assert.Equal(definition.OperationId, reader.GetGuid(5));
        Assert.Equal("Consumed", reader.GetString(6));
        Assert.Equal((byte)DurableCommandApprovalStatus.Granted, reader.GetByte(7));
        Assert.Equal((byte)DurableCommandApprovalStatus.Consumed, reader.GetByte(8));
        Assert.Equal("approval.consumed", reader.GetString(9));
        Assert.Equal(DecisionActorSha256, reader.GetString(10));
        Assert.Equal(DecisionTicketSha256, reader.GetString(11));
        Assert.Equal(DecisionIdempotencyKeySha256, reader.GetString(12));
        Assert.Equal(lease.LeaseOwner, reader.GetString(13));
        Assert.Equal(lease.FencingToken, reader.GetInt64(14));
        Assert.Equal(lease.WorkerVersion, reader.GetString(15));
        Assert.False(await reader.ReadAsync());
    }

    private static async Task AssertPreparedAndGrantedAsync(
        string connectionString,
        Guid operationId,
        Guid approvalId)
    {
        Assert.Equal((byte)DurableOperationStatus.Prepared, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT DispatchCount FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
        Assert.Equal((byte)DurableCommandApprovalStatus.Granted, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = '{approvalId}';"));
        Assert.Equal(2, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = '{approvalId}';"));
    }

    private static Task TakeOverJobLeaseAsync(
        string connectionString,
        AgentJournalExecutionLease lease) =>
        ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentJobs
            SET LeaseOwner = @LeaseOwner,
                FencingToken = @FencingToken,
                LeaseExpiresAt = DATEADD(minute, 5, SYSUTCDATETIME()),
                UpdatedAt = SYSUTCDATETIME()
            WHERE JobId = @JobId;
            """,
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = lease.LeaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken },
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });

    private static Task InsertLeasedJobAsync(string connectionString, ActionJournalLease lease) =>
        ExecuteAsync(
            connectionString,
            """
            INSERT agent.AgentJobs
            (
                JobId, Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                LeaseOwner, LeaseExpiresAt, FencingToken, IdempotencyKeyHash, IdempotencyRequestHash
            )
            VALUES
            (
                @JobId, 1, N'{}', SYSUTCDATETIME(), SYSUTCDATETIME(), 0,
                @LeaseOwner, DATEADD(minute, 5, SYSUTCDATETIME()), @FencingToken, NULL, NULL
            );
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = lease.LeaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });

    private static async Task ExecuteAsync(
        string connectionString,
        string commandText,
        params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 120;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string commandText)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 120;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? throw new InvalidOperationException("Scalar query returned NULL.")
            : (T)Convert.ChangeType(value, typeof(T));
    }

    private static string FindStoreSource() =>
        RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Journal", "SqlServerDurableOperationStore.cs");

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record Foundation(AgentJournalExecutionLease Lease);
    private sealed record PendingApproval(
        Guid ApprovalId,
        DurableCommandApprovalBinding Binding,
        DateTimeOffset UpdatedAt);
    private sealed record ResolverState(
        Guid OperationId,
        Guid ApprovalId,
        DurableCommandApprovalBinding Binding);
    private sealed record GrantedApproval(DurableCommandApprovalProof Proof);
}
