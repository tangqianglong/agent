using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using CodingAgent.EventArchive;
using CodingAgent.EventArchiveRestore;
using CodingAgent.EventRetention;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class EventArchiveRestoreSqlServerTests(SqlServerAgentJobStoreDatabase database)
{
    private static readonly DateTimeOffset EligibilityTimestamp =
        DateTimeOffset.Parse("2026-07-01T00:05:00Z");
    private static readonly DateTimeOffset CutoffTimestamp =
        DateTimeOffset.Parse("2026-08-01T00:00:00Z");

    [Fact]
    public void ProvisioningScript_DefinesMarkerBoundLeastPrivilegeRole()
    {
        var script = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "sql", "event-archive-restore-target.sql"));
        var normalized = string.Join(' ', script.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("CREATE TABLE agent.EventArchiveRestoreTarget", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$(EventArchiveRestoreMarkerSha256)", script, StringComparison.Ordinal);
        Assert.Contains("coding_agent_event_archive_restore", script, StringComparison.Ordinal);
        Assert.Contains("coding_agent_event_archive_restore_recovery", script, StringComparison.Ordinal);
        Assert.Contains("GRANT SELECT, INSERT ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GRANT SELECT, INSERT ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GRANT SELECT ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GRANT SELECT ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.EventArchiveRestoreTarget", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobs", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CREATE ROLE, CREATE USER, EXECUTE TO coding_agent_event_archive_restore;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CREATE ROLE, CREATE USER, EXECUTE TO coding_agent_event_archive_restore_recovery;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IMPERSONATE ANY USER", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT UPDATE", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT DELETE", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT ALTER", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT CONTROL", script, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SqlSource_PreservesOwnerThroughSelectOnlyDiscoveryAndLoad()
    {
        database.RequireAvailable();
        var marker = new string('E', 64);
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        var snapshot = CreateSnapshot(Guid.NewGuid());
        await InsertSqlArchiveSourceSnapshotAsync(adminConnection, snapshot);
        await using var login = await RestoreLogin.CreateRecoveryAsync(adminConnection, databaseName);
        await using var source = new SqlServerEventArchiveSource(login.ConnectionString, 30);

        await source.InitializeAsync(CancellationToken.None);
        var candidate = Assert.Single(await source.DiscoverAsync(
            null,
            CutoffTimestamp,
            1,
            CancellationToken.None));
        var observation = await source.LoadCompleteJobAsync(
            candidate,
            pageSize: 1,
            maxEventsPerJob: 10,
            CancellationToken.None);

        Assert.NotNull(observation);
        Assert.Equal(snapshot.Owner, observation.Snapshot.Owner);
        Assert.Equal(snapshot.Idempotency, observation.Snapshot.Idempotency);
        Assert.Equivalent(snapshot.Job, observation.Snapshot.Job, strict: true);
        Assert.Equivalent(snapshot.Events, observation.Snapshot.Events, strict: true);
        Assert.Equal(EligibilityTimestamp, observation.EligibilityTimestampUtc);
    }

    [Fact]
    public void SqlTargetPermissionValidation_UsesEffectiveUserTokenAndEngineAwareLoginScans()
    {
        var sql = SqlServerEventArchiveRestoreTarget.PermissionValidationSql;

        Assert.Contains("sys.database_permissions AS permissions", sql, StringComparison.Ordinal);
        Assert.Contains("sys.user_token AS tokens", sql, StringComparison.Ordinal);
        Assert.Contains("HAS_PERMS_BY_NAME(target_principal.name, N'USER', N'IMPERSONATE')", sql, StringComparison.Ordinal);
        const string supportedPrincipalTypes =
            "target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')";
        Assert.Equal(2, sql.Split(supportedPrincipalTypes, StringSplitOptions.None).Length - 1);
        Assert.Contains("target_principal.name <> SUSER_SNAME()", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("SUSER_ID()", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORIGINAL_LOGIN() <> SUSER_SNAME()", sql, StringComparison.Ordinal);
        Assert.Contains("sys.dm_exec_sessions AS session_context", sql, StringComparison.Ordinal);
        Assert.Contains("session_context.session_id = @@SPID", sql, StringComparison.Ordinal);
        Assert.Contains(
            "session_context.security_id = session_context.original_security_id",
            sql,
            StringComparison.Ordinal);
        Assert.Contains("SERVERPROPERTY(N'EngineEdition')", sql, StringComparison.Ordinal);
        Assert.Contains("@EngineEdition IN (1, 2, 3, 4, 8)", sql, StringComparison.Ordinal);
        Assert.Contains("sys.fn_my_permissions(", sql, StringComparison.Ordinal);
        Assert.Contains("sys.fn_my_permissions(NULL, N'SERVER')", sql, StringComparison.Ordinal);
        Assert.Contains("N'LOGIN'", sql, StringComparison.Ordinal);
        Assert.Contains("N'VIEW DEFINITION'", sql, StringComparison.Ordinal);
        Assert.Contains("N'VIEW SECURITY DEFINITION'", sql, StringComparison.Ordinal);
        Assert.Contains("N'VIEW PERFORMANCE DEFINITION'", sql, StringComparison.Ordinal);
        Assert.Contains("N'VIEW CRYPTOGRAPHICALLY SECURED DEFINITION'", sql, StringComparison.Ordinal);
        Assert.Contains("N'VIEW ANY DEFINITION'", sql, StringComparison.Ordinal);
        Assert.Contains("N'VIEW ANY SECURITY DEFINITION'", sql, StringComparison.Ordinal);
        Assert.Contains("N'VIEW ANY PERFORMANCE DEFINITION'", sql, StringComparison.Ordinal);
        Assert.Contains("N'VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION'", sql, StringComparison.Ordinal);
        Assert.Contains("IS_ROLEMEMBER(@RequiredRole)", sql, StringComparison.Ordinal);
        Assert.Contains("column_info.name", sql, StringComparison.Ordinal);
        Assert.Contains("N'COLUMN'", sql, StringComparison.Ordinal);
        Assert.Contains("object_permission.permission_name = N'EXECUTE'", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("IMPERSONATE ANY USER", sql, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(SqlServerDatabasePrincipalMapping.Certificate, false)]
    [InlineData(SqlServerDatabasePrincipalMapping.AsymmetricKey, false)]
    [InlineData(SqlServerDatabasePrincipalMapping.Certificate, true)]
    [InlineData(SqlServerDatabasePrincipalMapping.AsymmetricKey, true)]
    public async Task CryptographicDatabaseUser_CannotBeTargetOfImpersonateGrant(
        SqlServerDatabasePrincipalMapping mapping,
        bool recoveryReadOnly)
    {
        database.RequireAvailable();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = recoveryReadOnly
            ? await RestoreLogin.CreateRecoveryAsync(adminConnection, databaseName)
            : await RestoreLogin.CreateAsync(adminConnection, databaseName);
        await using var target = await SqlServerDatabaseImpersonationTarget.CreateAsync(
            adminConnection,
            mapping);
        await using var visibilityConnection = new SqlConnection(login.ConnectionString);
        await visibilityConnection.OpenAsync();

        Assert.Equal(
            0,
            await CountVisibleDatabasePrincipalAsync(
                visibilityConnection,
                target.UserName));
        Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(visibilityConnection));

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => target.GrantImpersonateAsync(login.LoginName));

        Assert.Equal(4606, exception.Number);
        Assert.Equal(
            0,
            await CountVisibleDatabasePrincipalAsync(
                visibilityConnection,
                target.UserName));
        Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(visibilityConnection));
    }
    [SqlServerConfiguredTheory]
    [InlineData(SqlServerLoginPrincipalMapping.Certificate, false)]
    [InlineData(SqlServerLoginPrincipalMapping.AsymmetricKey, false)]
    [InlineData(SqlServerLoginPrincipalMapping.Certificate, true)]
    [InlineData(SqlServerLoginPrincipalMapping.AsymmetricKey, true)]
    public async Task CryptographicServerLogin_CannotBeTargetOfImpersonateGrant(
        SqlServerLoginPrincipalMapping mapping,
        bool recoveryReadOnly)
    {
        database.RequireAvailable();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = recoveryReadOnly
            ? await RestoreLogin.CreateRecoveryAsync(adminConnection, databaseName)
            : await RestoreLogin.CreateAsync(adminConnection, databaseName);
        await using var target = await SqlServerLoginImpersonationTarget.CreateAsync(
            adminConnection,
            mapping);
        await using var visibilityConnection = new SqlConnection(login.ConnectionString);
        await visibilityConnection.OpenAsync();

        Assert.Equal(
            0,
            await CountVisibleServerPrincipalAsync(
                visibilityConnection,
                target.LoginName));
        Assert.Equal(0, await CountBroadServerMetadataPermissionsAsync(visibilityConnection));

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => target.GrantImpersonateAsync(login.LoginName));

        Assert.Equal(4606, exception.Number);
        Assert.Equal(
            0,
            await CountVisibleServerPrincipalAsync(
                visibilityConnection,
                target.LoginName));
        Assert.Equal(0, await CountBroadServerMetadataPermissionsAsync(visibilityConnection));
    }
    [SqlServerConfiguredTheory]
    [InlineData(false, 51206)]
    [InlineData(true, 51211)]
    public async Task SqlTargetPermissionValidation_RejectsBroadDatabaseMetadataVisibility(
        bool recoveryReadOnly,
        int expectedErrorNumber)
    {
        database.RequireAvailable();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = recoveryReadOnly
            ? await RestoreLogin.CreateRecoveryAsync(adminConnection, databaseName)
            : await RestoreLogin.CreateAsync(adminConnection, databaseName);
        await login.GrantDatabaseViewDefinitionAsync();

        await using var connection = new SqlConnection(login.ConnectionString);
        await connection.OpenAsync();
        Assert.True(await CountBroadDatabaseMetadataPermissionsAsync(connection) > 0);
        await using var command = connection.CreateCommand();
        command.CommandText = SqlServerEventArchiveRestoreTarget.PermissionValidationSql;
        command.Parameters.Add(
            new SqlParameter("@RecoveryReadOnly", SqlDbType.Bit)
            {
                Value = recoveryReadOnly
            });

        var exception = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());

        Assert.Equal(expectedErrorNumber, exception.Number);
        Assert.Contains("privilege", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task SqlRestore_MinimalIdentityCommitsAuthoritativeRowsAndSafeEvidence()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        var connectionEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_CONNECTION", login.ConnectionString);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(archive.RootPath, "sql-restore-evidence.json");
        try
        {
            var error = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(archive, connectionEnvironment, databaseName, markerEnvironment, evidencePath, evidenceKeyEnvironment, "--json"),
                new StringWriter(), error, CancellationToken.None);

            Assert.True(
                exitCode == EventArchiveRestoreCommand.SuccessExitCode,
                $"Expected SQL restore success but received exit code {exitCode}: {error}");
            Assert.Equal(string.Empty, error.ToString());
            var row = await ReadSingleJobAsync(adminConnection);
            Assert.Equal(archive.Snapshot.Job.JobId, row.JobId);
            Assert.Equal((byte)AgentJobStatus.Succeeded, row.Status);
            Assert.Equal(archive.Snapshot.Owner.TenantIdSha256, row.TenantIdSha256);
            Assert.Equal(archive.Snapshot.Owner.PrincipalIdSha256, row.PrincipalIdSha256);
            Assert.Equal(EligibilityTimestamp, row.UpdatedAt);
            Assert.Null(row.NextAttemptAt);
            Assert.Null(row.LeaseOwner);
            Assert.Null(row.LeaseExpiresAt);
            Assert.Equal(0, row.FencingToken);
            Assert.Null(row.DeploymentRouteSchemaVersion);
            Assert.Null(row.DeploymentRouteSha256);
            Assert.Equal(2, await CountAsync(adminConnection, events: true));

            var restoredJob = JsonSerializer.Deserialize<AgentRunJob>(row.Payload, EventArchiveJson.CreatePersistenceOptions());
            Assert.NotNull(restoredJob);
            Assert.Equal(archive.Snapshot.Job.JobId, restoredJob.JobId);
            Assert.Equal(archive.Snapshot.Job.CompletedAt, restoredJob.CompletedAt);

            var evidence = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                await File.ReadAllBytesAsync(evidencePath), EventArchiveJson.CreatePersistenceOptions());
            Assert.NotNull(evidence);
            Assert.Equal("SqlServer", evidence.Target.Provider);
            Assert.True(evidence.Execution.Transactional);
            Assert.False(evidence.Execution.AtomicPublish);
            Assert.Equal(3, evidence.Execution.FullArchiveReadPasses);
            Assert.True(evidence.Integrity.IsClean);
            Assert.Equal(EventArchiveRestoreEvidenceManager.SchemaVersion, evidence.SchemaVersion);
            var expectedRuntimePolicy = await EventArchiveRestoreRuntimePolicyManager.ReadAsync(
                archive.RuntimePolicyPath,
                CancellationToken.None);
            Assert.Equal(expectedRuntimePolicy, evidence.RuntimePolicy);
            Assert.NotNull(evidence.Publication);
            Assert.Equal(EventArchiveRestoreEvidenceManager.DirectPublicationMode, evidence.Publication.Mode);
            Assert.Equal(
                EventArchiveRestorePreparedReceiptManager.SchemaVersion,
                evidence.Publication.PreparedReceiptSchemaVersion);
            Assert.Equal(expectedRuntimePolicy, evidence.Publication.PublicationRuntimePolicy);
            Assert.Equal(3, evidence.Publication.RuntimePolicyReadPasses);
            Assert.True(evidence.Publication.RuntimePolicyStableAcrossPasses);
            Assert.NotNull(evidence.RuntimeObservation);
            Assert.Equal(archive.RuntimeObservation.ObservationId, evidence.RuntimeObservation.ObservationId);
            Assert.Equal(evidence.RuntimeObservation, evidence.Publication.PublicationRuntimeObservation);
            Assert.Equal(3, evidence.Publication.RuntimeObservationReadPasses);
            Assert.True(evidence.Publication.RuntimeObservationStableAcrossPasses);

            var receipt = JsonSerializer.Deserialize<EventArchiveRestorePreparedReceipt>(
                await File.ReadAllBytesAsync(GetPreparedReceiptPath(evidencePath)),
                EventArchiveJson.CreatePersistenceOptions());
            Assert.NotNull(receipt);
            Assert.Equal(EventArchiveRestorePreparedReceiptManager.SchemaVersion, receipt.SchemaVersion);
            Assert.Equal(expectedRuntimePolicy, receipt.RuntimePolicy);
            Assert.Equal(evidence.RuntimeObservation, receipt.RuntimeObservation);

            var verifyOutput = new StringWriter();
            var verifyError = new StringWriter();
            var verifyExitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence",
                    "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--json"
                ],
                verifyOutput,
                verifyError,
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, verifyExitCode);
            Assert.Equal(string.Empty, verifyError.ToString());
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                verifyOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions());
            Assert.NotNull(report);
            Assert.True(report.RuntimePolicyRequired);
            Assert.True(report.RuntimePolicyValid);
            Assert.True(report.RuntimeObservationRequired);
            Assert.True(report.RuntimeObservationValid);
            Assert.True(report.IsClean);

            var text = await File.ReadAllTextAsync(evidencePath);
            Assert.DoesNotContain(login.LoginName, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(login.Password, text, StringComparison.Ordinal);
            Assert.DoesNotContain(databaseName, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(adminConnection, text, StringComparison.OrdinalIgnoreCase);
            var dataSource = new SqlConnectionStringBuilder(adminConnection).DataSource;
            Assert.DoesNotContain($"Server={dataSource}", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain($"Data Source={dataSource}", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("archive-fixture-task", text, StringComparison.Ordinal);
        }
        finally
        {
            Clear(connectionEnvironment, markerEnvironment, evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlRecovery_RebuildsEvidenceWithoutMutatingArchiveDatabaseOrReceipt()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        await using var recoveryLogin = await RestoreLogin.CreateRecoveryAsync(adminConnection, databaseName);
        var connectionEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_CONNECTION", login.ConnectionString);
        var recoveryConnectionEnvironment = SetSecret(
            "CODING_AGENT_RECOVER_SQL_CONNECTION",
            recoveryLogin.ConnectionString);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(archive.RootPath, "sql-recovery-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        var recoveryRuntimePolicyPath = await WriteRuntimePolicyAsync(
            archive.RootPath,
            "sql-recovery-runtime-policy.json",
            "2345678");
        var recoveryRuntimeObservation =
            await EventArchiveRestoreRuntimeObservationTestFactory.CreateAsync(
                recoveryRuntimePolicyPath,
                archive.RootPath,
                "sql-recovery-runtime");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(
                    archive,
                    connectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            File.Delete(evidencePath);

            var archiveBefore = await SnapshotFileHashesAsync(archive.ArchivePath);
            var databaseBefore = await ComputeRestoredRowsSha256Async(adminConnection);
            var receiptBefore = SHA256.HashData(await File.ReadAllBytesAsync(receiptPath));
            var output = new StringWriter();
            var error = new StringWriter();
            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildRecoveryArgumentsWithRuntimePolicy(
                    archive,
                    recoveryConnectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment,
                    recoveryRuntimePolicyPath,
                    recoveryRuntimeObservation,
                    "--json"),
                output,
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, recoveryExitCode);
            Assert.Equal(string.Empty, error.ToString());
            Assert.Equal(archiveBefore, await SnapshotFileHashesAsync(archive.ArchivePath));
            Assert.Equal(databaseBefore, await ComputeRestoredRowsSha256Async(adminConnection));
            var receiptAfter = SHA256.HashData(await File.ReadAllBytesAsync(receiptPath));
            Assert.True(CryptographicOperations.FixedTimeEquals(receiptBefore, receiptAfter));
            Assert.Equal(1, await CountAsync(adminConnection, events: false));
            Assert.Equal(2, await CountAsync(adminConnection, events: true));

            var evidence = JsonSerializer.Deserialize<EventArchiveRestoreEvidence>(
                await File.ReadAllBytesAsync(evidencePath),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.Equal(EventArchiveRestoreEvidenceManager.SchemaVersion, evidence.SchemaVersion);
            Assert.Equal(EventArchiveRestoreEvidenceManager.RecoveredPublicationMode, evidence.Publication!.Mode);
            Assert.Null(evidence.Publication.TargetCommittedAtUtc);
            Assert.True(evidence.Publication.RecoveryCommandReadOnly);
            Assert.Equal(evidence.CompletedAtUtc, evidence.Publication.PostCommitTargetVerifiedAtUtc);
            Assert.Equal(Convert.ToHexString(receiptBefore), evidence.Publication.PreparedReceiptSha256);
            Assert.Equal(
                EventArchiveRestorePreparedReceiptManager.SchemaVersion,
                evidence.Publication.PreparedReceiptSchemaVersion);
            var originalRuntimePolicy = await EventArchiveRestoreRuntimePolicyManager.ReadAsync(
                archive.RuntimePolicyPath,
                CancellationToken.None);
            var recoveryRuntimePolicy = await EventArchiveRestoreRuntimePolicyManager.ReadAsync(
                recoveryRuntimePolicyPath,
                CancellationToken.None);
            Assert.NotEqual(originalRuntimePolicy.BundleSha256, recoveryRuntimePolicy.BundleSha256);
            Assert.Equal(originalRuntimePolicy, evidence.RuntimePolicy);
            Assert.Equal(recoveryRuntimePolicy, evidence.Publication.PublicationRuntimePolicy);
            Assert.Equal(2, evidence.Publication.RuntimePolicyReadPasses);
            Assert.True(evidence.Publication.RuntimePolicyStableAcrossPasses);
            Assert.NotNull(evidence.RuntimeObservation);
            Assert.Equal(archive.RuntimeObservation.ObservationId, evidence.RuntimeObservation.ObservationId);
            Assert.NotNull(evidence.Publication.PublicationRuntimeObservation);
            Assert.Equal(
                recoveryRuntimeObservation.ObservationId,
                evidence.Publication.PublicationRuntimeObservation.ObservationId);
            Assert.NotEqual(evidence.RuntimeObservation, evidence.Publication.PublicationRuntimeObservation);
            Assert.Equal(2, evidence.Publication.RuntimeObservationReadPasses);
            Assert.True(evidence.Publication.RuntimeObservationStableAcrossPasses);
            var receipt = JsonSerializer.Deserialize<EventArchiveRestorePreparedReceipt>(
                await File.ReadAllBytesAsync(receiptPath),
                EventArchiveJson.CreatePersistenceOptions())!;
            Assert.Equal(EventArchiveRestorePreparedReceiptManager.SchemaVersion, receipt.SchemaVersion);
            Assert.Equal(originalRuntimePolicy, receipt.RuntimePolicy);
            Assert.Equal(evidence.RuntimeObservation, receipt.RuntimeObservation);

            var verifyOutput = new StringWriter();
            var verifyError = new StringWriter();
            var verifyExitCode = await EventArchiveRestoreCommand.RunAsync(
                [
                    "verify-evidence",
                    "--evidence", evidencePath,
                    "--evidence-key-env", evidenceKeyEnvironment,
                    "--json"
                ],
                verifyOutput,
                verifyError,
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, verifyExitCode);
            Assert.Equal(string.Empty, verifyError.ToString());
            var report = JsonSerializer.Deserialize<EventArchiveRestoreEvidenceCheckReport>(
                verifyOutput.ToString(),
                EventArchiveJson.CreatePersistenceOptions());
            Assert.NotNull(report);
            Assert.True(report.RuntimePolicyRequired);
            Assert.True(report.RuntimePolicyValid);
            Assert.True(report.RuntimeObservationRequired);
            Assert.True(report.RuntimeObservationValid);
            Assert.True(report.IsClean);
        }
        finally
        {
            Clear(
                connectionEnvironment,
                recoveryConnectionEnvironment,
                markerEnvironment,
                evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlRecoveryIdentity_NativeSqlPermissionsRejectMutationAndDdlWithoutChangingInputs()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var restoreLogin = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        await using var recoveryLogin = await RestoreLogin.CreateRecoveryAsync(adminConnection, databaseName);
        var connectionEnvironment = SetSecret(
            "CODING_AGENT_RESTORE_SQL_CONNECTION",
            restoreLogin.ConnectionString);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(archive.RootPath, "sql-native-recovery-denial-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(
                    archive,
                    connectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);

            var archiveBefore = await SnapshotFileHashesAsync(archive.ArchivePath);
            var databaseBefore = await ComputeRestoredRowsSha256Async(adminConnection);
            var receiptBefore = SHA256.HashData(await File.ReadAllBytesAsync(receiptPath));
            var evidenceBefore = SHA256.HashData(await File.ReadAllBytesAsync(evidencePath));

            await AssertRecoveryIdentityNativePermissionsAsync(recoveryLogin.ConnectionString);

            Assert.Equal(archiveBefore, await SnapshotFileHashesAsync(archive.ArchivePath));
            Assert.Equal(databaseBefore, await ComputeRestoredRowsSha256Async(adminConnection));
            var receiptAfter = SHA256.HashData(await File.ReadAllBytesAsync(receiptPath));
            var evidenceAfter = SHA256.HashData(await File.ReadAllBytesAsync(evidencePath));
            Assert.True(CryptographicOperations.FixedTimeEquals(receiptBefore, receiptAfter));
            Assert.True(CryptographicOperations.FixedTimeEquals(evidenceBefore, evidenceAfter));
            Assert.Equal(1, await CountAsync(adminConnection, events: false));
            Assert.Equal(2, await CountAsync(adminConnection, events: true));
        }
        finally
        {
            Clear(connectionEnvironment, markerEnvironment, evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlRecovery_TamperedCommittedPayloadFailsWithoutEvidencePublication()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        await using var recoveryLogin = await RestoreLogin.CreateRecoveryAsync(adminConnection, databaseName);
        var connectionEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_CONNECTION", login.ConnectionString);
        var recoveryConnectionEnvironment = SetSecret(
            "CODING_AGENT_RECOVER_SQL_CONNECTION",
            recoveryLogin.ConnectionString);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(archive.RootPath, "sql-tampered-target-evidence.json");
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(
                    archive,
                    connectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            File.Delete(evidencePath);
            await TamperRestoredJobPayloadAsync(adminConnection);

            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildRecoveryArguments(
                    archive,
                    recoveryConnectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, recoveryExitCode);
            Assert.False(File.Exists(evidencePath));
            Assert.Equal(1, await CountAsync(adminConnection, events: false));
            Assert.Equal(2, await CountAsync(adminConnection, events: true));
        }
        finally
        {
            Clear(
                connectionEnvironment,
                recoveryConnectionEnvironment,
                markerEnvironment,
                evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlRecovery_TamperedPreparedReceiptFailsWithoutDatabaseMutationOrEvidencePublication()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        await using var recoveryLogin = await RestoreLogin.CreateRecoveryAsync(adminConnection, databaseName);
        var connectionEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_CONNECTION", login.ConnectionString);
        var recoveryConnectionEnvironment = SetSecret(
            "CODING_AGENT_RECOVER_SQL_CONNECTION",
            recoveryLogin.ConnectionString);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(archive.RootPath, "sql-tampered-receipt-evidence.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(
                    archive,
                    connectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            File.Delete(evidencePath);
            var databaseBefore = await ComputeRestoredRowsSha256Async(adminConnection);

            var receipt = JsonNode.Parse(await File.ReadAllTextAsync(receiptPath))!.AsObject();
            receipt["execution"]!["events"] = 3;
            await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());

            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildRecoveryArguments(
                    archive,
                    recoveryConnectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.IntegrityFailureExitCode, recoveryExitCode);
            Assert.False(File.Exists(evidencePath));
            Assert.Equal(databaseBefore, await ComputeRestoredRowsSha256Async(adminConnection));
        }
        finally
        {
            Clear(
                connectionEnvironment,
                recoveryConnectionEnvironment,
                markerEnvironment,
                evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlRecovery_WriteCapableRestoreIdentityIsRejectedWithoutMutation()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        var connectionEnvironment = SetSecret(
            "CODING_AGENT_RESTORE_SQL_CONNECTION",
            login.ConnectionString);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(archive.RootPath, "sql-write-identity-recovery.json");
        var receiptPath = GetPreparedReceiptPath(evidencePath);
        try
        {
            var restoreExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(
                    archive,
                    connectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                new StringWriter(),
                CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.SuccessExitCode, restoreExitCode);
            File.Delete(evidencePath);

            var databaseBefore = await ComputeRestoredRowsSha256Async(adminConnection);
            var receiptBefore = SHA256.HashData(await File.ReadAllBytesAsync(receiptPath));
            var error = new StringWriter();
            var recoveryExitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildRecoveryArguments(
                    archive,
                    connectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.ReadWriteFailureExitCode, recoveryExitCode);
            Assert.Contains("error 51210", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(evidencePath));
            Assert.Equal(databaseBefore, await ComputeRestoredRowsSha256Async(adminConnection));
            var receiptAfter = SHA256.HashData(await File.ReadAllBytesAsync(receiptPath));
            Assert.True(CryptographicOperations.FixedTimeEquals(receiptBefore, receiptAfter));
        }
        finally
        {
            Clear(connectionEnvironment, markerEnvironment, evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredTheory]
    [InlineData("direct-user-impersonate")]
    [InlineData("nested-role-impersonate")]
    [InlineData("public-impersonate")]
    [InlineData("column-update")]
    public async Task SqlRestore_ProhibitedEffectivePermissionIsRejectedBeforeWriting(
        string permissionShape)
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        var targetUserName = await ApplyProhibitedRestorePermissionAsync(
            adminConnection,
            login.LoginName,
            permissionShape);
        await AssertProhibitedPermissionIsEffectiveAsync(
            login.ConnectionString,
            targetUserName,
            permissionShape);
        var connectionEnvironment = SetSecret(
            "CODING_AGENT_RESTORE_SQL_CONNECTION",
            login.ConnectionString);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(
            archive.RootPath,
            $"sql-prohibited-permission-{permissionShape}.json");
        try
        {
            var error = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(
                    archive,
                    connectionEnvironment,
                    databaseName,
                    markerEnvironment,
                    evidencePath,
                    evidenceKeyEnvironment),
                new StringWriter(),
                error,
                CancellationToken.None);

            Assert.Equal(EventArchiveRestoreCommand.ReadWriteFailureExitCode, exitCode);
            Assert.Contains("error 51206", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, await CountAsync(adminConnection, events: false));
            Assert.Equal(0, await CountAsync(adminConnection, events: true));
            Assert.False(File.Exists(evidencePath));
            Assert.False(File.Exists(GetPreparedReceiptPath(evidencePath)));
        }
        finally
        {
            Clear(connectionEnvironment, markerEnvironment, evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlRestore_WrongMarkerAndNonEmptyTargetFailClosed()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        var connectionEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_CONNECTION", login.ConnectionString);
        var wrongMarkerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", RandomUpperSha256());
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        try
        {
            var wrongEvidence = Path.Combine(archive.RootPath, "wrong-marker.json");
            var wrongExit = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(archive, connectionEnvironment, databaseName, wrongMarkerEnvironment, wrongEvidence, evidenceKeyEnvironment),
                new StringWriter(), new StringWriter(), CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.ReadWriteFailureExitCode, wrongExit);
            Assert.Equal(0, await CountAsync(adminConnection, events: false));
            Assert.Equal(0, await CountAsync(adminConnection, events: true));
            Assert.False(File.Exists(wrongEvidence));

            await InsertSentinelJobAndEventAsync(adminConnection);
            var nonEmptyEvidence = Path.Combine(archive.RootPath, "non-empty.json");
            var nonEmptyExit = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(archive, connectionEnvironment, databaseName, markerEnvironment, nonEmptyEvidence, evidenceKeyEnvironment),
                new StringWriter(), new StringWriter(), CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.ReadWriteFailureExitCode, nonEmptyExit);
            Assert.Equal(1, await CountAsync(adminConnection, events: false));
            Assert.Equal(1, await CountAsync(adminConnection, events: true));
            Assert.False(File.Exists(nonEmptyEvidence));
        }
        finally
        {
            Clear(connectionEnvironment, wrongMarkerEnvironment, markerEnvironment, evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlRestore_WriteFailureRollsBackEntireTransaction()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        await InstallRejectingTriggerAsync(adminConnection);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        await using var login = await RestoreLogin.CreateAsync(adminConnection, databaseName);
        var connectionEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_CONNECTION", login.ConnectionString);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(archive.RootPath, "rollback.json");
        try
        {
            var error = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(archive, connectionEnvironment, databaseName, markerEnvironment, evidencePath, evidenceKeyEnvironment),
                new StringWriter(), error, CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.ReadWriteFailureExitCode, exitCode);
            Assert.Contains("error 51230", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(login.Password, error.ToString(), StringComparison.Ordinal);
            Assert.Equal(0, await CountAsync(adminConnection, events: false));
            Assert.Equal(0, await CountAsync(adminConnection, events: true));
            Assert.False(File.Exists(evidencePath));
        }
        finally
        {
            Clear(connectionEnvironment, markerEnvironment, evidenceKeyEnvironment);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlRestore_PrivilegedServerIdentityIsRejectedBeforeWriting()
    {
        database.RequireAvailable();
        using var archive = await SqlArchiveFixture.CreateAsync();
        var marker = RandomUpperSha256();
        var adminConnection = await CreateRestoreTargetDatabaseAsync(marker);
        var databaseName = new SqlConnectionStringBuilder(adminConnection).InitialCatalog;
        var connectionEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_CONNECTION", adminConnection);
        var markerEnvironment = SetSecret("CODING_AGENT_RESTORE_SQL_MARKER", marker);
        var evidenceKeyEnvironment = SetRandomKey("CODING_AGENT_RESTORE_SQL_EVIDENCE");
        var evidencePath = Path.Combine(archive.RootPath, "privileged.json");
        try
        {
            var error = new StringWriter();
            var exitCode = await EventArchiveRestoreCommand.RunAsync(
                BuildArguments(archive, connectionEnvironment, databaseName, markerEnvironment, evidencePath, evidenceKeyEnvironment),
                new StringWriter(), error, CancellationToken.None);
            Assert.Equal(EventArchiveRestoreCommand.ReadWriteFailureExitCode, exitCode);
            Assert.Contains("error 51203", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, await CountAsync(adminConnection, events: false));
            Assert.Equal(0, await CountAsync(adminConnection, events: true));
            Assert.False(File.Exists(evidencePath));
        }
        finally
        {
            Clear(connectionEnvironment, markerEnvironment, evidenceKeyEnvironment);
        }
    }

    private async Task<string> CreateRestoreTargetDatabaseAsync(string marker)
    {
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var target = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("deploy", "sql", "event-archive-restore-target.sql"))
            .Replace("$(EventArchiveRestoreMarkerSha256)", marker, StringComparison.Ordinal);
        return await database.CreateDatabaseAsync($"{schema}\nGO\n{target}");
    }

    private static string GetPreparedReceiptPath(string evidencePath) =>
        evidencePath + ".prepared.json";

    private static async Task<string?> ApplyProhibitedRestorePermissionAsync(
        string adminConnectionString,
        string loginName,
        string permissionShape)
    {
        await using var connection = new SqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
        {
            Value = loginName
        });

        if (permissionShape == "column-update")
        {
            command.CommandText = """
                REVOKE UPDATE ON OBJECT::agent.AgentJobs
                    FROM coding_agent_event_archive_restore;

                DECLARE @Sql nvarchar(max) =
                    N'GRANT UPDATE (Payload) ON OBJECT::agent.AgentJobs TO ' +
                    QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            await command.ExecuteNonQueryAsync();
            return null;
        }

        var targetUserName = $"restore_impersonation_target_{Guid.NewGuid():N}";
        command.Parameters.Add(new SqlParameter("@TargetUserName", SqlDbType.NVarChar, 128)
        {
            Value = targetUserName
        });
        command.CommandText = permissionShape switch
        {
            "direct-user-impersonate" => """
                DECLARE @Sql nvarchar(max) =
                    N'CREATE USER ' + QUOTENAME(@TargetUserName) + N' WITHOUT LOGIN;' +
                    N'GRANT IMPERSONATE ON USER::' + QUOTENAME(@TargetUserName) +
                    N' TO ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """,
            "public-impersonate" => """
                DECLARE @Sql nvarchar(max) =
                    N'CREATE USER ' + QUOTENAME(@TargetUserName) + N' WITHOUT LOGIN;' +
                    N'GRANT IMPERSONATE ON USER::' + QUOTENAME(@TargetUserName) +
                    N' TO public;';
                EXEC sys.sp_executesql @Sql;
                """,
            "nested-role-impersonate" => """
                DECLARE @InnerRole sysname = N'restore_impersonation_inner_' + REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N'');
                DECLARE @OuterRole sysname = N'restore_impersonation_outer_' + REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N'');
                DECLARE @Sql nvarchar(max) =
                    N'CREATE USER ' + QUOTENAME(@TargetUserName) + N' WITHOUT LOGIN;' +
                    N'CREATE ROLE ' + QUOTENAME(@InnerRole) + N' AUTHORIZATION dbo;' +
                    N'CREATE ROLE ' + QUOTENAME(@OuterRole) + N' AUTHORIZATION dbo;' +
                    N'GRANT IMPERSONATE ON USER::' + QUOTENAME(@TargetUserName) +
                    N' TO ' + QUOTENAME(@InnerRole) + N';' +
                    N'ALTER ROLE ' + QUOTENAME(@InnerRole) + N' ADD MEMBER ' + QUOTENAME(@OuterRole) + N';' +
                    N'ALTER ROLE ' + QUOTENAME(@OuterRole) + N' ADD MEMBER ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(permissionShape))
        };
        await command.ExecuteNonQueryAsync();
        return targetUserName;
    }

    private static async Task AssertProhibitedPermissionIsEffectiveAsync(
        string connectionString,
        string? targetUserName,
        string permissionShape)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        if (permissionShape == "column-update")
        {
            command.CommandText = """
                SELECT CONVERT(int, HAS_PERMS_BY_NAME(
                    N'agent.AgentJobs', N'OBJECT', N'UPDATE', N'Payload', N'COLUMN'));
                """;
        }
        else
        {
            command.CommandText = """
                SELECT CONVERT(int, HAS_PERMS_BY_NAME(@TargetUserName, N'USER', N'IMPERSONATE'));
                """;
            command.Parameters.Add(new SqlParameter("@TargetUserName", SqlDbType.NVarChar, 128)
            {
                Value = targetUserName ?? throw new InvalidOperationException("An impersonation target is required.")
            });
        }

        Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync()));
    }

    private static IReadOnlyList<string> BuildRecoveryArguments(
        SqlArchiveFixture archive,
        string connectionEnvironment,
        string databaseName,
        string markerEnvironment,
        string evidencePath,
        string evidenceKeyEnvironment,
        params string[] additional) =>
        BuildRecoveryArgumentsWithRuntimePolicy(
            archive,
            connectionEnvironment,
            databaseName,
            markerEnvironment,
            evidencePath,
            evidenceKeyEnvironment,
            archive.RuntimePolicyPath,
            archive.RuntimeObservation,
            additional);

    private static IReadOnlyList<string> BuildRecoveryArgumentsWithRuntimePolicy(
        SqlArchiveFixture archive,
        string connectionEnvironment,
        string databaseName,
        string markerEnvironment,
        string evidencePath,
        string evidenceKeyEnvironment,
        string runtimePolicyPath,
        RuntimeObservationTestInput runtimeObservation,
        params string[] additional)
    {
        var arguments = BuildArguments(
            archive,
            connectionEnvironment,
            databaseName,
            markerEnvironment,
            evidencePath,
            evidenceKeyEnvironment,
            additional).ToArray();
        arguments[0] = "recover-evidence";
        var runtimePolicyIndex = Array.IndexOf(arguments, "--runtime-policy");
        Assert.True(runtimePolicyIndex >= 0 && runtimePolicyIndex + 1 < arguments.Length);
        arguments[runtimePolicyIndex + 1] = runtimePolicyPath;
        ReplaceRuntimeObservationOptions(arguments, runtimeObservation);
        return arguments;
    }

    private static void ReplaceRuntimeObservationOptions(
        string[] arguments,
        RuntimeObservationTestInput observation)
    {
        ReplaceOptionValue(arguments, "--runtime-observation", observation.EnvelopePath);
        ReplaceOptionValue(
            arguments,
            "--runtime-observation-trust-bundle",
            observation.TrustBundlePath);
        ReplaceOptionValue(
            arguments,
            "--runtime-observation-trust-bundle-sha256",
            observation.TrustBundleSha256);
    }

    private static void ReplaceOptionValue(string[] arguments, string option, string value)
    {
        var index = Array.IndexOf(arguments, option);
        Assert.True(index >= 0 && index + 1 < arguments.Length);
        arguments[index + 1] = value;
    }

    private static IReadOnlyList<string> BuildArguments(
        SqlArchiveFixture archive, string connectionEnvironment, string databaseName,
        string markerEnvironment, string evidencePath, string evidenceKeyEnvironment,
        params string[] additional)
    {
        var args = new List<string>
        {
            "restore", "--archive", archive.ArchivePath, "--key-env", archive.ArchiveKeyEnvironment,
            "--target-provider", "sqlserver", "--connection-string-env", connectionEnvironment,
            "--expected-database", databaseName, "--target-marker-sha256-env", markerEnvironment,
            "--evidence", evidencePath, "--evidence-key-env", evidenceKeyEnvironment,
            "--runtime-policy", archive.RuntimePolicyPath,
            "--runtime-observation", archive.RuntimeObservation.EnvelopePath,
            "--runtime-observation-trust-bundle", archive.RuntimeObservation.TrustBundlePath,
            "--runtime-observation-trust-bundle-sha256", archive.RuntimeObservation.TrustBundleSha256,
            "--runtime-observation-min-sequence", "1",
            "--runtime-observation-min-trust-bundle-sequence", "1",
            "--timeout-seconds", "60"
        };
        args.AddRange(additional);
        return args;
    }

    private static async Task<RestoredJobRow> ReadSingleJobAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT JobId, Status, Payload, UpdatedAt, NextAttemptAt, LeaseOwner, LeaseExpiresAt,
                   FencingToken, DeploymentRouteSchemaVersion, DeploymentRouteSha256,
                   TenantIdSha256, PrincipalIdSha256
            FROM agent.AgentJobs;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var row = new RestoredJobRow(
            reader.GetGuid(0), reader.GetByte(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetInt16(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.GetString(10), reader.GetString(11));
        Assert.False(await reader.ReadAsync());
        return row;
    }

    private static async Task<int> CountAsync(string connectionString, bool events)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = events
            ? "SELECT COUNT(*) FROM agent.AgentJobEvents;"
            : "SELECT COUNT(*) FROM agent.AgentJobs;";
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ComputeRestoredRowsSha256Async(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT * FROM agent.AgentJobs ORDER BY JobId FOR JSON PATH, INCLUDE_NULL_VALUES),
                (SELECT * FROM agent.AgentJobEvents ORDER BY JobId, Sequence FOR JSON PATH, INCLUDE_NULL_VALUES);
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var payload = Encoding.UTF8.GetBytes($"{reader.GetString(0)}\n{reader.GetString(1)}");
        try
        {
            return Convert.ToHexString(SHA256.HashData(payload));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static async Task<string[]> SnapshotFileHashesAsync(string root)
    {
        var values = new List<string>();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(path => Path.GetRelativePath(root, path), StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            values.Add($"{relative}:{Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)))}");
        }
        return values.ToArray();
    }

    private static async Task TamperRestoredJobPayloadAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE agent.AgentJobs
            SET Payload = JSON_MODIFY(Payload, '$.currentMessage', N'tampered-after-commit');
            """;
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task InsertSqlArchiveSourceSnapshotAsync(
        string connectionString,
        AgentJobSnapshot snapshot)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO agent.AgentJobs
                (
                    JobId, TenantIdSha256, PrincipalIdSha256,
                    Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                    NextAttemptAt, LeaseOwner, LeaseExpiresAt, FencingToken,
                    IdempotencyKeyHash, IdempotencyRequestHash,
                    DeploymentRouteSchemaVersion, DeploymentRouteSha256
                )
                VALUES
                (
                    @JobId, @TenantIdSha256, @PrincipalIdSha256,
                    @Status, @Payload, @CreatedAt, @UpdatedAt, @CancellationRequested,
                    NULL, NULL, NULL, 0,
                    @IdempotencyKeyHash, @IdempotencyRequestHash,
                    NULL, NULL
                );
                """;
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
            {
                Value = snapshot.Job.JobId
            });
            command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.VarChar, 64)
            {
                Value = snapshot.Owner.TenantIdSha256
            });
            command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.VarChar, 64)
            {
                Value = snapshot.Owner.PrincipalIdSha256
            });
            command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt)
            {
                Value = (byte)snapshot.Job.Status
            });
            command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(snapshot.Job, EventArchiveJson.CreatePersistenceOptions())
            });
            command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset)
            {
                Value = snapshot.Job.CreatedAt
            });
            command.Parameters.Add(new SqlParameter("@UpdatedAt", SqlDbType.DateTimeOffset)
            {
                Value = EligibilityTimestamp
            });
            command.Parameters.Add(new SqlParameter("@CancellationRequested", SqlDbType.Bit)
            {
                Value = snapshot.Job.CancellationRequested
            });
            command.Parameters.Add(new SqlParameter("@IdempotencyKeyHash", SqlDbType.Char, 64)
            {
                Value = (object?)snapshot.Idempotency?.KeyHash ?? DBNull.Value
            });
            command.Parameters.Add(new SqlParameter("@IdempotencyRequestHash", SqlDbType.Char, 64)
            {
                Value = (object?)snapshot.Idempotency?.RequestHash ?? DBNull.Value
            });
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        foreach (var jobEvent in snapshot.Events)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO agent.AgentJobEvents(JobId, Sequence, Payload, CreatedAt)
                VALUES(@JobId, @Sequence, @Payload, @CreatedAt);
                """;
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
            {
                Value = snapshot.Job.JobId
            });
            command.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.BigInt)
            {
                Value = jobEvent.Sequence
            });
            command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(jobEvent, EventArchiveJson.CreatePersistenceOptions())
            });
            command.Parameters.Add(new SqlParameter("@CreatedAt", SqlDbType.DateTimeOffset)
            {
                Value = jobEvent.Progress.Timestamp
            });
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        await transaction.CommitAsync();
    }

    private static async Task InsertSentinelJobAndEventAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();

            INSERT INTO agent.AgentJobs
            (
                JobId, TenantIdSha256, PrincipalIdSha256, Status, Payload, CreatedAt, UpdatedAt
            )
            VALUES
            (
                @JobId, @TenantIdSha256, @PrincipalIdSha256, 3, N'{"attempt":1}', @Now, @Now
            );

            INSERT INTO agent.AgentJobEvents(JobId, Sequence, Payload, CreatedAt)
            VALUES(@JobId, 1, N'{}', @Now);
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = Guid.NewGuid() });
        command.Parameters.Add(new SqlParameter("@TenantIdSha256", SqlDbType.Char, 64)
        {
            Value = AgentResourceOwner.LocalDevelopment.TenantIdSha256
        });
        command.Parameters.Add(new SqlParameter("@PrincipalIdSha256", SqlDbType.Char, 64)
        {
            Value = AgentResourceOwner.LocalDevelopment.PrincipalIdSha256
        });
        Assert.Equal(2, await command.ExecuteNonQueryAsync());
        await transaction.CommitAsync();
    }

    private static async Task InstallRejectingTriggerAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER agent.RejectEventArchiveRestoreInsert ON agent.AgentJobEvents AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                THROW 51230, 'Injected restore Event insert failure.', 1;
            END;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertRecoveryIdentityNativePermissionsAsync(string connectionString)
    {
        (string Operation, string Sql, int ExpectedError)[] attempts =
        [
            (
                "marker INSERT",
                "INSERT INTO agent.EventArchiveRestoreTarget(ControlId, MarkerSha256) " +
                "VALUES(1, REPLICATE('0', 64));",
                229),
            (
                "marker UPDATE",
                "UPDATE agent.EventArchiveRestoreTarget SET MarkerSha256 = MarkerSha256 WHERE ControlId = 1;",
                229),
            (
                "marker DELETE",
                "DELETE FROM agent.EventArchiveRestoreTarget WHERE ControlId = 1;",
                229),
            (
                "AgentJobs INSERT",
                "INSERT INTO agent.AgentJobs(JobId, Status, Payload, CreatedAt, UpdatedAt) " +
                "VALUES(NEWID(), 0, N'{}', SYSUTCDATETIME(), SYSUTCDATETIME());",
                229),
            (
                "AgentJobs UPDATE",
                "UPDATE agent.AgentJobs SET Payload = Payload WHERE 1 = 0;",
                229),
            (
                "AgentJobs DELETE",
                "DELETE FROM agent.AgentJobs WHERE 1 = 0;",
                229),
            (
                "AgentJobs ALTER",
                "ALTER TABLE agent.AgentJobs ADD RecoveryIdentityMustNotCreate int NULL;",
                229),
            (
                "AgentJobEvents INSERT",
                "INSERT INTO agent.AgentJobEvents(JobId, Sequence, Payload, CreatedAt) " +
                "VALUES(NEWID(), 2147483647, N'{}', SYSUTCDATETIME());",
                229),
            (
                "AgentJobEvents UPDATE",
                "UPDATE agent.AgentJobEvents SET Payload = Payload WHERE 1 = 0;",
                229),
            (
                "AgentJobEvents DELETE",
                "DELETE FROM agent.AgentJobEvents WHERE 1 = 0;",
                229),
            (
                "AgentJobEvents ALTER",
                "ALTER TABLE agent.AgentJobEvents ADD RecoveryIdentityMustNotCreate int NULL;",
                229),
            (
                "database CREATE TABLE",
                "CREATE TABLE dbo.RecoveryIdentityMustNotCreate(Id int NOT NULL);",
                262)
        ];

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var attempt in attempts)
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = attempt.Sql;
            SqlException exception;
            try
            {
                exception = await Assert.ThrowsAsync<SqlException>(async () =>
                    await command.ExecuteNonQueryAsync());
            }
            finally
            {
                await transaction.RollbackAsync();
            }

            var acceptedError = exception.Number == attempt.ExpectedError ||
                (attempt.Operation.EndsWith(" ALTER", StringComparison.Ordinal) && exception.Number == 1088);
            Assert.True(
                acceptedError,
                $"Expected SQL Server to reject {attempt.Operation} with error " +
                $"{attempt.ExpectedError} or the metadata-hiding error 1088, but received " +
                $"{exception.Number}: {exception.Message}");
        }
    }

    private static async Task<int> CountVisibleDatabasePrincipalAsync(
        SqlConnection connection,
        string principalName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.database_principals WHERE name = @PrincipalName;";
        command.Parameters.Add(new SqlParameter("@PrincipalName", SqlDbType.NVarChar, 128)
        {
            Value = principalName
        });
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountVisibleServerPrincipalAsync(
        SqlConnection connection,
        string principalName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.server_principals WHERE name = @PrincipalName;";
        command.Parameters.Add(new SqlParameter("@PrincipalName", SqlDbType.NVarChar, 128)
        {
            Value = principalName
        });
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountBroadDatabaseMetadataPermissionsAsync(
        SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM sys.fn_my_permissions(NULL, N'DATABASE')
            WHERE permission_name IN
            (
                N'VIEW DEFINITION',
                N'VIEW SECURITY DEFINITION',
                N'VIEW PERFORMANCE DEFINITION',
                N'VIEW CRYPTOGRAPHICALLY SECURED DEFINITION'
            );
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> CountBroadServerMetadataPermissionsAsync(
        SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM sys.fn_my_permissions(NULL, N'SERVER')
            WHERE permission_name IN
            (
                N'VIEW ANY DEFINITION',
                N'VIEW ANY SECURITY DEFINITION',
                N'VIEW ANY PERFORMANCE DEFINITION',
                N'VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION'
            );
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<string> WriteRuntimePolicyAsync(
        string root,
        string fileName,
        string digestCharacters = "ABCDEF1")
    {
        Assert.Equal(7, digestCharacters.Length);
        Assert.All(digestCharacters, character => Assert.True(
            character is >= '0' and <= '9' or >= 'A' and <= 'F'));
        var path = Path.Combine(root, fileName);
        var bundle = new EventArchiveRestoreRuntimePolicyBundle(
            EventArchiveRestoreRuntimePolicyManager.SchemaVersion,
            new string(digestCharacters[0], 64),
            new string(digestCharacters[1], 64),
            new string(digestCharacters[2], 64),
            new string(digestCharacters[3], 64),
            new string(digestCharacters[4], 64),
            new string(digestCharacters[5], 64),
            new string(digestCharacters[6], 64));
        var json = JsonSerializer.Serialize(bundle, EventArchiveJson.CreatePersistenceOptions());
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes(json + "\n"));
        return path;
    }

    private static string RandomUpperSha256()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string SetRandomKey(string prefix)
    {
        var name = $"{prefix}_{Guid.NewGuid():N}";
        var bytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            Environment.SetEnvironmentVariable(name, Convert.ToBase64String(bytes));
            return name;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string SetSecret(string prefix, string value)
    {
        var name = $"{prefix}_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(name, value);
        return name;
    }

    private static void Clear(params string[] names)
    {
        foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
    }

    private sealed record RestoredJobRow(
        Guid JobId, byte Status, string Payload, DateTimeOffset UpdatedAt,
        DateTimeOffset? NextAttemptAt, string? LeaseOwner, DateTimeOffset? LeaseExpiresAt,
        long FencingToken, short? DeploymentRouteSchemaVersion, string? DeploymentRouteSha256,
        string TenantIdSha256, string PrincipalIdSha256);

    private sealed class RestoreLogin : IAsyncDisposable
    {
        private readonly string _adminConnectionString;
        private bool _disposed;

        private RestoreLogin(string admin, string name, string password, string connection)
        {
            _adminConnectionString = admin;
            LoginName = name;
            Password = password;
            ConnectionString = connection;
        }

        public string LoginName { get; }
        public string Password { get; }
        public string ConnectionString { get; }

        public static Task<RestoreLogin> CreateAsync(string adminConnection, string databaseName) =>
            CreateAsync(
                adminConnection,
                databaseName,
                "coding_agent_event_archive_restore",
                "coding_agent_restore");

        public static Task<RestoreLogin> CreateRecoveryAsync(
            string adminConnection,
            string databaseName) =>
            CreateAsync(
                adminConnection,
                databaseName,
                "coding_agent_event_archive_restore_recovery",
                "coding_agent_restore_recovery");

        private static async Task<RestoreLogin> CreateAsync(
            string adminConnection,
            string databaseName,
            string roleName,
            string loginPrefix)
        {
            var name = $"{loginPrefix}_{Guid.NewGuid():N}";
            var password = $"Restore_{Guid.NewGuid():N}!9aA";
            var masterBuilder = new SqlConnectionStringBuilder(adminConnection) { InitialCatalog = "master", Pooling = false };
            await using (var connection = new SqlConnection(masterBuilder.ConnectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    DECLARE @Sql nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@Name) +
                        N' WITH PASSWORD = ' + QUOTENAME(@Password, NCHAR(39)) +
                        N', CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF;';
                    EXEC sys.sp_executesql @Sql;
                    """;
                command.Parameters.Add(new SqlParameter("@Name", SqlDbType.NVarChar, 128) { Value = name });
                command.Parameters.Add(new SqlParameter("@Password", SqlDbType.NVarChar, 128) { Value = password });
                await command.ExecuteNonQueryAsync();
            }

            try
            {
                await using var connection = new SqlConnection(adminConnection);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    DECLARE @Sql nvarchar(max) = N'CREATE USER ' + QUOTENAME(@Name) + N' FOR LOGIN ' + QUOTENAME(@Name) + N';' +
                        N'ALTER ROLE ' + QUOTENAME(@RoleName) + N' ADD MEMBER ' + QUOTENAME(@Name) + N';';
                    EXEC sys.sp_executesql @Sql;
                    """;
                command.Parameters.Add(new SqlParameter("@Name", SqlDbType.NVarChar, 128) { Value = name });
                command.Parameters.Add(new SqlParameter("@RoleName", SqlDbType.NVarChar, 128) { Value = roleName });
                await command.ExecuteNonQueryAsync();

                var builder = new SqlConnectionStringBuilder(adminConnection)
                {
                    InitialCatalog = databaseName,
                    UserID = name,
                    Password = password,
                    IntegratedSecurity = false,
                    PersistSecurityInfo = false,
                    Pooling = false,
                    ApplicationName = "CodingAgent.EventArchiveRestore.IntegrationTests"
                };
                return new RestoreLogin(adminConnection, name, password, builder.ConnectionString);
            }
            catch
            {
                await DropAsync(adminConnection, name);
                throw;
            }
        }

        public async Task GrantDatabaseViewDefinitionAsync()
        {
            await using var connection = new SqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @Sql nvarchar(max) =
                    N'GRANT VIEW DEFINITION TO ' + QUOTENAME(@LoginName) + N';';
                EXEC sys.sp_executesql @Sql;
                """;
            command.Parameters.Add(
                new SqlParameter("@LoginName", SqlDbType.NVarChar, 128) { Value = LoginName });
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            SqlConnection.ClearAllPools();
            await DropAsync(_adminConnectionString, LoginName);
        }

        private static async Task DropAsync(string adminConnection, string name)
        {
            await using (var connection = new SqlConnection(adminConnection))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    IF DATABASE_PRINCIPAL_ID(@Name) IS NOT NULL
                    BEGIN
                        DECLARE @Sql nvarchar(max) = N'DROP USER ' + QUOTENAME(@Name) + N';';
                        EXEC sys.sp_executesql @Sql;
                    END;
                    """;
                command.Parameters.Add(new SqlParameter("@Name", SqlDbType.NVarChar, 128) { Value = name });
                await command.ExecuteNonQueryAsync();
            }

            var masterBuilder = new SqlConnectionStringBuilder(adminConnection) { InitialCatalog = "master", Pooling = false };
            await using var master = new SqlConnection(masterBuilder.ConnectionString);
            await master.OpenAsync();
            await using var drop = master.CreateCommand();
            drop.CommandText = """
                IF SUSER_ID(@Name) IS NOT NULL
                BEGIN
                    DECLARE @Sql nvarchar(max) = N'DROP LOGIN ' + QUOTENAME(@Name) + N';';
                    EXEC sys.sp_executesql @Sql;
                END;
                """;
            drop.Parameters.Add(new SqlParameter("@Name", SqlDbType.NVarChar, 128) { Value = name });
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class SqlArchiveFixture : IDisposable
    {
        private readonly TemporaryDirectory _directory;
        private SqlArchiveFixture(
            TemporaryDirectory directory,
            string archivePath,
            string keyEnvironment,
            string runtimePolicyPath,
            RuntimeObservationTestInput runtimeObservation,
            AgentJobSnapshot snapshot)
        {
            _directory = directory;
            ArchivePath = archivePath;
            ArchiveKeyEnvironment = keyEnvironment;
            RuntimePolicyPath = runtimePolicyPath;
            RuntimeObservation = runtimeObservation;
            Snapshot = snapshot;
        }

        public string RootPath => _directory.Path;
        public string ArchivePath { get; }
        public string ArchiveKeyEnvironment { get; }
        public string RuntimePolicyPath { get; }
        public RuntimeObservationTestInput RuntimeObservation { get; }
        public AgentJobSnapshot Snapshot { get; }

        public static async Task<SqlArchiveFixture> CreateAsync()
        {
            var directory = new TemporaryDirectory();
            var keyEnvironment = $"CODING_AGENT_RESTORE_SQL_ARCHIVE_{Guid.NewGuid():N}";
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                Environment.SetEnvironmentVariable(keyEnvironment, Convert.ToBase64String(key));
                var snapshot = CreateSnapshot(Guid.NewGuid());
                var candidate = EventArchiveSourceValidation.CreateCandidate(snapshot, EligibilityTimestamp);
                var planPath = Path.Combine(directory.Path, "plan.json");
                var archivePath = Path.Combine(directory.Path, "archive");
                await File.WriteAllTextAsync(planPath, JsonSerializer.Serialize(
                    CreatePlan(candidate), EventArchiveJson.CreatePersistenceOptions(indented: true)));
                var options = new EventArchiveOptions(
                    EventArchiveOperation.Create, EventArchiveProvider.SqlServer, null,
                    "UNUSED_SQL_ARCHIVE_CONNECTION", planPath, archivePath, keyEnvironment,
                    null, CutoffTimestamp, 24, 100, 100, 1000, 4 * 1024 * 1024, 30, false);
                await using var source = new StableSqlArchiveSource(candidate, snapshot);
                await EventArchiveCreator.CreateAsync(source, options, key, CancellationToken.None);
                var runtimePolicyPath = await WriteRuntimePolicyAsync(directory.Path, "runtime-policy.json");
                var runtimeObservation =
                    await EventArchiveRestoreRuntimeObservationTestFactory.CreateAsync(
                        runtimePolicyPath,
                        directory.Path,
                        "runtime");
                return new SqlArchiveFixture(
                    directory,
                    archivePath,
                    keyEnvironment,
                    runtimePolicyPath,
                    runtimeObservation,
                    snapshot);
            }
            catch
            {
                Environment.SetEnvironmentVariable(keyEnvironment, null);
                directory.Dispose();
                throw;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(ArchiveKeyEnvironment, null);
            _directory.Dispose();
        }

        private static EventRetentionReport CreatePlan(EventArchiveCandidate candidate) => new(
            EventArchiveCreator.RetentionPlanSchemaVersionV1,
            DateTimeOffset.UtcNow,
            "SqlServer",
            true,
            false,
            new EventRetentionPolicy(
                CutoffTimestamp, 24, "agent.AgentJobs.UpdatedAt",
                [AgentJobStatus.Succeeded, AgentJobStatus.Failed, AgentJobStatus.Cancelled],
                1, 100, 1000),
            new EventRetentionDataset(1, 0, 1, candidate.EventCount, 1, null),
            new EventRetentionCandidateSummary(1, candidate.EventCount, 1, 1, 0, 0, 0, 0),
            new EventRetentionValidationSummary(1, candidate.EventCount, candidate.EventCount, 1),
            new EventRetentionIntegritySummary(
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, false, true),
            ["Integration fixture for the isolated SQL restore target."],
            null);
    }

    private sealed class StableSqlArchiveSource(
        EventArchiveCandidate candidate, AgentJobSnapshot snapshot) : IEventArchiveSource
    {
        public string ProviderName => "SqlServer";
        public string EligibilityTimestampSource => "agent.AgentJobs.UpdatedAt";
        public IReadOnlyList<string> Limitations => ["Stable SQL-provider integration fixture."];
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<EventArchiveCandidate>> DiscoverAsync(
            DateTimeOffset? fromUtc, DateTimeOffset cutoffUtc, int maxJobs, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<EventArchiveCandidate>>([candidate]);
        }
        public Task<EventArchiveJobObservation?> LoadCompleteJobAsync(
            EventArchiveCandidate requested, int pageSize, int maxEventsPerJob, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<EventArchiveJobObservation?>(new EventArchiveJobObservation(EligibilityTimestamp, snapshot));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static AgentJobSnapshot CreateSnapshot(Guid jobId)
    {
        var events = new List<AgentJobEvent> { CreateEvent(jobId, 1), CreateEvent(jobId, 2) };
        return new AgentJobSnapshot(
            new AgentRunJob
            {
                JobId = jobId,
                Request = new AgentRunRequest
                {
                    ConversationId = Guid.NewGuid(),
                    Task = "archive-fixture-task",
                    ProjectPath = "C:\\archive-fixture",
                    SourceIdentity = "archive-fixture-source"
                },
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded,
                CurrentMessage = "archive-fixture-message",
                LastEventSequence = events.Count,
                CreatedAt = EligibilityTimestamp.AddMinutes(-10),
                StartedAt = EligibilityTimestamp.AddMinutes(-9),
                CompletedAt = EligibilityTimestamp
            },
            events)
        {
            Idempotency = new AgentJobIdempotency(new string('a', 64), new string('b', 64)),
            Owner = new AgentResourceOwner(new string('c', 64), new string('d', 64))
        };
    }

    private static AgentJobEvent CreateEvent(Guid jobId, long sequence) => new()
    {
        JobId = jobId,
        Sequence = sequence,
        Progress = new AgentRunProgress
        {
            RunId = Guid.NewGuid(),
            Status = AgentRunStatus.Developing,
            EventType = "archive.fixture",
            Message = "archive-fixture-event",
            WorkItemId = "archive-work-item",
            Role = "developer",
            Attempt = 1,
            Timestamp = EligibilityTimestamp.AddMinutes(-8).AddSeconds(sequence)
        }
    };

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"coding-agent-event-archive-sql-restore-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }
        public string Path { get; }
        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
