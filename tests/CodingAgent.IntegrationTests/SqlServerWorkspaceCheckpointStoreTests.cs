using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerWorkspaceCheckpointStoreTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void SchemaScript_DefinesWorkspaceCheckpointContractAndMinimalPermissions()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalized = Regex.Replace(script, @"\s+", " ");

        Assert.Contains("CREATE TABLE agent.AgentWorkspaceCheckpoints", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CanonicalRoot nvarchar(2048) NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CanonicalSourcePath nvarchar(2048) NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SourceStatus nvarchar(max) NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CleanupMode tinyint NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CleanupBranchHeadObjectId nvarchar(128) NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("THROW 51031", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("THROW 51032", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT UQ_AgentWorkspaceCheckpoints_RunAttempt UNIQUE NONCLUSTERED (RunAttemptId)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentWorkspaceCheckpoints_MarkerState CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CK_AgentWorkspaceCheckpoints_State CHECK (State >= 0 AND State <= 8)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "State NOT IN (0, 5) OR MarkerHash IS NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "State NOT IN (5, 6, 7, 8) OR Kind = 1",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "FailureClass = N'workspace-checkpoint'",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CREATE NONCLUSTERED INDEX IX_AgentWorkspaceCheckpoints_Resume ON agent.AgentWorkspaceCheckpoints(JobId, State, UpdatedAt) INCLUDE (RunAttemptId, Generation, LastFencingToken)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentWorkspaceCheckpoints TO coding_agent_runtime",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT DELETE ON OBJECT::agent.AgentWorkspaceCheckpoints",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT ALTER ON OBJECT::agent.AgentWorkspaceCheckpoints",
            normalized,
            StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaScript_IsIdempotentAndValidatorAcceptsWorkspaceCheckpointSchema()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();

        await database.ApplySchemaAsync(connectionString);
        await new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity).InitializeAsync();
    }

    [SqlServerConfiguredFact]
    public async Task SchemaUpgrade_RebindsWorkspaceConstraintsAsEnabledAndTrusted()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                NOCHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_State;
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                NOCHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_MarkerState;
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                NOCHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_Lifecycle;
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                NOCHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent;
            """);

        await database.ApplySchemaAsync(connectionString);

        Assert.Equal(
            4,
            await ScalarAsync<int>(
                connectionString,
                """
                SELECT COUNT(*)
                FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'agent.AgentWorkspaceCheckpoints')
                  AND name IN
                  (
                      N'CK_AgentWorkspaceCheckpoints_State',
                      N'CK_AgentWorkspaceCheckpoints_MarkerState',
                      N'CK_AgentWorkspaceCheckpoints_Lifecycle',
                      N'CK_AgentWorkspaceCheckpoints_CleanupIntent'
                  )
                  AND is_disabled = 0
                  AND is_not_trusted = 0;
                """));
        await new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity).InitializeAsync();
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_PersistsFullDefinitionAndIsIdempotentAcrossStoreInstances()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        var firstStore = new SqlServerWorkspaceCheckpointStore(connectionString);
        var secondStore = new SqlServerWorkspaceCheckpointStore(connectionString);

        var created = await firstStore.GetOrCreateAsync(foundation.Lease, definition);
        var duplicate = await secondStore.GetOrCreateAsync(foundation.Lease, definition);
        var acquired = await secondStore.AcquireAsync(foundation.Lease, foundation.Lease.RunAttemptId);

        Assert.Equal(WorkspaceCheckpointState.Creating, created.State);
        Assert.Equal(definition, created.Definition);
        Assert.Equal(created, duplicate);
        Assert.Equal(created, acquired);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentWorkspaceCheckpoints;"));
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_RestoresFrozenIdentityButRejectsStableDefinitionDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        var created = await store.GetOrCreateAsync(foundation.Lease, definition);

        var recoveryProposal = definition with
        {
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid()
        };
        var restored = await store.GetOrCreateAsync(foundation.Lease, recoveryProposal);
        Assert.Equal(created.Definition.WorkspaceId, restored.Definition.WorkspaceId);
        Assert.Equal(created.Definition.Generation, restored.Definition.Generation);

        var drifted = recoveryProposal with { SourceIdentity = Hash("different-source") };
        var exception = await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.GetOrCreateAsync(foundation.Lease, drifted));
        Assert.DoesNotContain(definition.CanonicalRoot, exception.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(definition.CanonicalSourcePath, exception.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task LeaseValidation_RejectsStaleFenceOwnerAndExpiredLease()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        await store.GetOrCreateAsync(foundation.Lease, definition);

        var takeover = foundation.Lease with { LeaseOwner = "workspace-worker-2", FencingToken = 2 };
        await SetJobLeaseAsync(connectionString, foundation.Lease.JobId, takeover.LeaseOwner, 2, 5);
        var takenOver = await store.AcquireAsync(takeover, takeover.RunAttemptId);
        Assert.Equal(takeover.LeaseOwner, takenOver.LastLeaseOwner);
        Assert.Equal(2, takenOver.LastFencingToken);

        await SetJobLeaseAsync(
            connectionString,
            foundation.Lease.JobId,
            foundation.Lease.LeaseOwner,
            foundation.Lease.FencingToken,
            5);
        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            store.AcquireAsync(foundation.Lease, foundation.Lease.RunAttemptId));

        var sameFenceDifferentOwner = takeover with { LeaseOwner = "workspace-worker-3" };
        await SetJobLeaseAsync(
            connectionString,
            foundation.Lease.JobId,
            sameFenceDifferentOwner.LeaseOwner,
            sameFenceDifferentOwner.FencingToken,
            5);
        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            store.AcquireAsync(sameFenceDifferentOwner, sameFenceDifferentOwner.RunAttemptId));

        await SetJobLeaseAsync(connectionString, foundation.Lease.JobId, takeover.LeaseOwner, 2, -1);
        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            store.AcquireAsync(takeover, takeover.RunAttemptId));
    }

    [SqlServerConfiguredFact]
    public async Task LeaseValidation_RejectsRunAttemptIdentityAndStatusMismatch()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);

        var badAttemptId = foundation.Lease with { RunAttemptId = Guid.NewGuid() };
        await AssertLeaseRejectedAsync(store, badAttemptId, CreateDefinition(badAttemptId));

        var badRunId = foundation.Lease with { RunId = Guid.NewGuid() };
        await AssertLeaseRejectedAsync(store, badRunId, CreateDefinition(badRunId));

        var badAttemptNo = foundation.Lease with { AttemptNo = foundation.Lease.AttemptNo + 1 };
        await AssertLeaseRejectedAsync(store, badAttemptNo, CreateDefinition(badAttemptNo));

        await ExecuteAsync(
            connectionString,
            "UPDATE agent.AgentRunAttempts SET Status = 2, FinalizationTargetStatus = 2, FinalizationStartedAt = SYSUTCDATETIME() WHERE RunAttemptId = @RunAttemptId;",
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = foundation.Lease.RunAttemptId
            });
        await AssertLeaseRejectedAsync(store, foundation.Lease, CreateDefinition(foundation.Lease));
    }

    [SqlServerConfiguredFact]
    public async Task Lifecycle_IsRecoverableIdempotentAndFreezesMarkerHash()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var firstStore = new SqlServerWorkspaceCheckpointStore(connectionString);
        var secondStore = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        var created = await firstStore.GetOrCreateAsync(foundation.Lease, definition);
        var markerHash = Hash("workspace-marker");
        var createDispatched = await firstStore.DispatchGitWorktreeCreationAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);
        Assert.Equal(WorkspaceCheckpointState.GitWorktreeCreateDispatched, createDispatched.State);
        Assert.Equal(createDispatched, await secondStore.DispatchGitWorktreeCreationAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation));

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            firstStore.BeginCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                CleanupIntent()));

        var active = await firstStore.ActivateAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            markerHash);
        var duplicateActive = await secondStore.ActivateAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            markerHash);
        Assert.Equal(WorkspaceCheckpointState.Active, active.State);
        Assert.Equal(markerHash, active.MarkerHash);
        Assert.Equal(active, duplicateActive);
        Assert.True(active.UpdatedAt >= created.UpdatedAt);

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            secondStore.ActivateAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                Hash("different-marker")));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            firstStore.CompleteCleanupAsync(foundation.Lease, definition.WorkspaceId, definition.Generation));

        var pending = await firstStore.BeginCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            CleanupIntent());
        Assert.Equal(WorkspaceCheckpointState.CleanupPending, pending.State);
        Assert.Equal(markerHash, pending.MarkerHash);
        Assert.Equal(CleanupIntent(), pending.CleanupIntent);
        Assert.Equal(pending, await secondStore.BeginCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
                CleanupIntent()));

        var removalDispatched = await firstStore.DispatchGitWorktreeRemovalAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);
        Assert.Equal(WorkspaceCheckpointState.GitWorktreeRemovalDispatched, removalDispatched.State);
        var removed = await secondStore.ConfirmGitWorktreeRemovedAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);
        Assert.Equal(WorkspaceCheckpointState.GitWorktreeRemoved, removed.State);
        var branchDispatched = await firstStore.DispatchGitBranchDeletionAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);
        Assert.Equal(WorkspaceCheckpointState.GitBranchDeletionDispatched, branchDispatched.State);
        var cleaned = await secondStore.CompleteCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);
        Assert.Equal(WorkspaceCheckpointState.Cleaned, cleaned.State);
        Assert.Equal(markerHash, cleaned.MarkerHash);
        Assert.Equal(CleanupIntent(), cleaned.CleanupIntent);
        Assert.Equal(cleaned, await firstStore.CompleteCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation));
        Assert.Equal(cleaned, await firstStore.BeginCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
                CleanupIntent()));
    }

    [SqlServerConfiguredFact]
    public async Task ManualRecovery_IsFrozenAndCannotReturnToAutomaticLifecycle()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        var markerHash = Hash("manual-recovery-marker");
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.ActivateAsync(foundation.Lease, definition.WorkspaceId, definition.Generation, markerHash);

        var manual = await store.MarkManualRecoveryAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            "workspace-marker-invalid");
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("workspace-marker-invalid", manual.ManualRecoveryReason);
        Assert.Equal(markerHash, manual.MarkerHash);
        Assert.Equal(manual, await store.MarkManualRecoveryAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            "workspace-marker-invalid"));
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, (await store.AcquireAsync(
            foundation.Lease,
            foundation.Lease.RunAttemptId)).State);
        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, (await store.GetOrCreateAsync(
            foundation.Lease,
            definition)).State);

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.MarkManualRecoveryAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                "different-reason"));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.ActivateAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                markerHash));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                CleanupIntent()));
        Assert.Equal("workspace-checkpoint", await ScalarAsync<string>(
            connectionString,
            "SELECT FailureClass FROM agent.AgentWorkspaceCheckpoints;"));
    }

    [SqlServerConfiguredFact]
    public async Task CleanupIntent_DuplicateMismatchAndInvalidObjectIdsAreRejected()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.ActivateAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            Hash("cleanup-intent-marker"));
        var intent = CleanupIntent();
        var pending = await store.BeginCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            intent);

        Assert.Equal(intent, pending.CleanupIntent);
        Assert.Equal(pending, await store.BeginCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            intent));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                intent with { Mode = WorkspaceCleanupMode.PreserveGitBranch }));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                intent with { GitBranchHeadObjectId = Hash("different-cleanup-branch") }));

        var secondFoundation = await CreateFoundationAsync(connectionString);
        var secondDefinition = CreateDefinition(secondFoundation.Lease);
        await store.GetOrCreateAsync(secondFoundation.Lease, secondDefinition);
        await store.ActivateAsync(
            secondFoundation.Lease,
            secondDefinition.WorkspaceId,
            secondDefinition.Generation,
            Hash("invalid-oid-marker"));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                secondFoundation.Lease,
                secondDefinition.WorkspaceId,
                secondDefinition.Generation,
                new WorkspaceCleanupIntent
                {
                    Mode = WorkspaceCleanupMode.Delete,
                    GitBranchHeadObjectId = "ABC"
                }));
    }

    [SqlServerConfiguredFact]
    public async Task RestrictedCopyCleanup_RejectsPreserveModeAndGitObjectId()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateRestrictedDefinition(foundation.Lease);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.ActivateAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            Hash("restricted-cleanup-marker"));

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                new WorkspaceCleanupIntent { Mode = WorkspaceCleanupMode.PreserveGitBranch }));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                new WorkspaceCleanupIntent
                {
                    Mode = WorkspaceCleanupMode.Delete,
                    GitBranchHeadObjectId = Hash("unexpected-restricted-git-head")
                }));
    }

    [SqlServerConfiguredFact]
    public async Task CompleteCleanup_RejectsPersistedPendingStateWithoutFrozenIntent()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.ActivateAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            Hash("missing-intent-marker"));
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent;
            UPDATE agent.AgentWorkspaceCheckpoints
            SET State = 2, CleanupStartedAt = SYSUTCDATETIME(),
                CleanupMode = NULL, CleanupBranchHeadObjectId = NULL
            WHERE WorkspaceId = @WorkspaceId;
            """,
            new SqlParameter("@WorkspaceId", SqlDbType.UniqueIdentifier) { Value = definition.WorkspaceId });

        var exception = await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.CompleteCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation));
        Assert.Contains("persisted workspace checkpoint state is invalid", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task CleanedCheckpoint_CanEnterManualRecoveryButReasonRemainsFrozen()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.ActivateAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            Hash("cleaned-manual-marker"));
        await store.BeginCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            CleanupIntent());
        await store.DispatchGitWorktreeRemovalAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);
        await store.ConfirmGitWorktreeRemovedAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);
        await store.DispatchGitBranchDeletionAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);
        await store.CompleteCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation);

        var manual = await store.MarkManualRecoveryAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            "cleaned-physical-state-invalid");

        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("cleaned-physical-state-invalid", manual.ManualRecoveryReason);
        Assert.Equal(manual, await store.MarkManualRecoveryAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            "cleaned-physical-state-invalid"));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.MarkManualRecoveryAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                "different-reason"));
    }

    [SqlServerConfiguredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaUpgrade_RejectsLegacyGitCleanupRowsWithoutFrozenBranchObjectId(bool cleaned)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.ActivateAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            Hash("legacy-cleanup-marker"));
        await store.BeginCleanupAsync(
            foundation.Lease,
            definition.WorkspaceId,
            definition.Generation,
            CleanupIntent());
        if (cleaned)
        {
            await store.DispatchGitWorktreeRemovalAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation);
            await store.ConfirmGitWorktreeRemovedAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation);
            await store.DispatchGitBranchDeletionAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation);
            await store.CompleteCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation);
        }
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent;
            UPDATE agent.AgentWorkspaceCheckpoints
            SET CleanupMode = NULL, CleanupBranchHeadObjectId = NULL
            WHERE WorkspaceId = @WorkspaceId;
            """,
            new SqlParameter("@WorkspaceId", SqlDbType.UniqueIdentifier) { Value = definition.WorkspaceId });

        var exception = await Assert.ThrowsAsync<SqlException>(() => database.ApplySchemaAsync(connectionString));
        Assert.Equal(51031, exception.Number);
        Assert.Contains("frozen branch object ID", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task ConcurrentDuplicateCreationAndTransitions_ConvergeToOneCheckpoint()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var firstStore = new SqlServerWorkspaceCheckpointStore(connectionString);
        var secondStore = new SqlServerWorkspaceCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        var markerHash = Hash("concurrent-marker");

        var created = await Task.WhenAll(
            firstStore.GetOrCreateAsync(foundation.Lease, definition),
            secondStore.GetOrCreateAsync(foundation.Lease, definition));
        Assert.Equal(created[0], created[1]);

        var createDispatched = await Task.WhenAll(
            firstStore.DispatchGitWorktreeCreationAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation),
            secondStore.DispatchGitWorktreeCreationAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation));
        Assert.All(createDispatched, snapshot =>
            Assert.Equal(WorkspaceCheckpointState.GitWorktreeCreateDispatched, snapshot.State));

        var active = await Task.WhenAll(
            firstStore.ActivateAsync(foundation.Lease, definition.WorkspaceId, definition.Generation, markerHash),
            secondStore.ActivateAsync(foundation.Lease, definition.WorkspaceId, definition.Generation, markerHash));
        Assert.All(active, snapshot => Assert.Equal(WorkspaceCheckpointState.Active, snapshot.State));

        var pending = await Task.WhenAll(
            firstStore.BeginCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                CleanupIntent()),
            secondStore.BeginCleanupAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation,
                CleanupIntent()));
        Assert.All(pending, snapshot => Assert.Equal(WorkspaceCheckpointState.CleanupPending, snapshot.State));

        var removalDispatched = await Task.WhenAll(
            firstStore.DispatchGitWorktreeRemovalAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation),
            secondStore.DispatchGitWorktreeRemovalAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation));
        Assert.All(removalDispatched, snapshot =>
            Assert.Equal(WorkspaceCheckpointState.GitWorktreeRemovalDispatched, snapshot.State));

        var removed = await Task.WhenAll(
            firstStore.ConfirmGitWorktreeRemovedAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation),
            secondStore.ConfirmGitWorktreeRemovedAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation));
        Assert.All(removed, snapshot =>
            Assert.Equal(WorkspaceCheckpointState.GitWorktreeRemoved, snapshot.State));

        var branchDispatched = await Task.WhenAll(
            firstStore.DispatchGitBranchDeletionAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation),
            secondStore.DispatchGitBranchDeletionAsync(
                foundation.Lease,
                definition.WorkspaceId,
                definition.Generation));
        Assert.All(branchDispatched, snapshot =>
            Assert.Equal(WorkspaceCheckpointState.GitBranchDeletionDispatched, snapshot.State));

        var cleaned = await Task.WhenAll(
            firstStore.CompleteCleanupAsync(foundation.Lease, definition.WorkspaceId, definition.Generation),
            secondStore.CompleteCleanupAsync(foundation.Lease, definition.WorkspaceId, definition.Generation));
        Assert.All(cleaned, snapshot => Assert.Equal(WorkspaceCheckpointState.Cleaned, snapshot.State));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentWorkspaceCheckpoints;"));
    }

    public static TheoryData<string> WorkspaceSchemaDrifts => new()
    {
        { "ALTER TABLE agent.AgentWorkspaceCheckpoints ALTER COLUMN ErrorCode nvarchar(129) NULL;" },
        {
            """
            DROP INDEX IX_AgentWorkspaceCheckpoints_Resume ON agent.AgentWorkspaceCheckpoints;
            CREATE NONCLUSTERED INDEX IX_AgentWorkspaceCheckpoints_Resume
                ON agent.AgentWorkspaceCheckpoints(JobId, State, UpdatedAt)
                INCLUDE (RunAttemptId, Generation);
            """
        },
        { "ALTER TABLE agent.AgentWorkspaceCheckpoints NOCHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_MarkerState;" },
        { "ALTER TABLE agent.AgentWorkspaceCheckpoints NOCHECK CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent;" },
        {
            """
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent;
            ALTER TABLE agent.AgentWorkspaceCheckpoints ALTER COLUMN CleanupMode smallint NULL;
            """
        },
        {
            """
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                DROP CONSTRAINT CK_AgentWorkspaceCheckpoints_CleanupIntent;
            ALTER TABLE agent.AgentWorkspaceCheckpoints
                ALTER COLUMN CleanupBranchHeadObjectId nvarchar(127) NULL;
            """
        },
        { "ALTER TABLE agent.AgentWorkspaceCheckpoints NOCHECK CONSTRAINT FK_AgentWorkspaceCheckpoints_RunAttempt;" }
    };

    [SqlServerConfiguredTheory]
    [MemberData(nameof(WorkspaceSchemaDrifts))]
    public async Task StartupValidator_RejectsWorkspaceCheckpointSchemaDrift(string driftSql)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(connectionString, driftSql);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity).InitializeAsync());
        Assert.Contains("schema is incompatible", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AgentWorkspaceCheckpoints", exception.Message, StringComparison.OrdinalIgnoreCase);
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
            "workspace-worker-1",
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
                Hash("run-input:" + runId),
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

    private static WorkspaceCleanupIntent CleanupIntent() => new()
    {
        Mode = WorkspaceCleanupMode.Delete,
        GitBranchHeadObjectId = Hash("cleanup-branch-head")
    };

    private static WorkspaceCheckpointDefinition CreateDefinition(AgentJournalExecutionLease lease)
    {
        var identity = lease.RunAttemptId.ToString("N");
        var repositoryRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-repository", identity));
        var sourcePath = Path.Combine(repositoryRoot, "src");
        var workspaceRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "coding-agent-workspace", identity));
        return new WorkspaceCheckpointDefinition
        {
            JobId = lease.JobId,
            RunId = lease.RunId,
            RunAttemptId = lease.RunAttemptId,
            AttemptNo = lease.AttemptNo,
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid(),
            CanonicalRoot = workspaceRoot,
            CanonicalSourcePath = sourcePath,
            SourceIdentity = Hash("source:" + sourcePath),
            Kind = WorkspaceIsolationKind.GitWorktree,
            ProjectRelativePath = "src",
            RepositoryRoot = repositoryRoot,
            RepositoryIdentity = Hash("repository:" + repositoryRoot),
            WorktreeRoot = workspaceRoot,
            TemporaryBranch = "coding-agent/" + lease.RunId.ToString("N"),
            BaseHeadSha = Hash("head:" + lease.RunId),
            SourceBranch = "main",
            SourceStatus = " M src/changed.cs"
        };
    }

    private static WorkspaceCheckpointDefinition CreateRestrictedDefinition(AgentJournalExecutionLease lease)
    {
        var identity = lease.RunAttemptId.ToString("N");
        var sourcePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sql-workspace-source", identity));
        var workspaceRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sql-workspace-root", identity));
        return new WorkspaceCheckpointDefinition
        {
            JobId = lease.JobId,
            RunId = lease.RunId,
            RunAttemptId = lease.RunAttemptId,
            AttemptNo = lease.AttemptNo,
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid(),
            CanonicalRoot = workspaceRoot,
            CanonicalSourcePath = sourcePath,
            SourceIdentity = Hash("source:" + sourcePath),
            Kind = WorkspaceIsolationKind.RestrictedCopy,
            ProjectRelativePath = ".",
            SourceStatus = string.Empty
        };
    }

    private static Task AssertLeaseRejectedAsync(
        SqlServerWorkspaceCheckpointStore store,
        AgentJournalExecutionLease lease,
        WorkspaceCheckpointDefinition definition) =>
        Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            store.GetOrCreateAsync(lease, definition));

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

    private static Task SetJobLeaseAsync(
        string connectionString,
        Guid jobId,
        string owner,
        long fencingToken,
        int expiresInMinutes) =>
        ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentJobs
            SET LeaseOwner = @LeaseOwner,
                LeaseExpiresAt = DATEADD(minute, @ExpiresInMinutes, SYSUTCDATETIME()),
                FencingToken = @FencingToken,
                UpdatedAt = SYSUTCDATETIME()
            WHERE JobId = @JobId;
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = owner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = fencingToken },
            new SqlParameter("@ExpiresInMinutes", SqlDbType.Int) { Value = expiresInMinutes });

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

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record Foundation(AgentJournalExecutionLease Lease);
}

