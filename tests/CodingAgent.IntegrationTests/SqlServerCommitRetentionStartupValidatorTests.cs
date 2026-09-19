using System.Data;
using System.Text.RegularExpressions;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerCommitRetentionStartupValidatorTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public async Task StartupValidator_WhenDisabled_DoesNotReadConfigurationOrTouchDatabase()
    {
        var validator = new SqlServerCommitRetentionStartupValidator(
            new ThrowingConfiguration(),
            new AgentCommitRetentionOptions { Enabled = false },
            NullLogger<SqlServerCommitRetentionStartupValidator>.Instance);

        await validator.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StartupValidator_InvalidConnectionConfiguration_IsRedacted()
    {
        const string secret = "super-secret-retention-password";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = $"Server=localhost;Password={secret};Unsupported Keyword=value"
            })
            .Build();
        var validator = new SqlServerCommitRetentionStartupValidator(
            configuration,
            new AgentCommitRetentionOptions { Enabled = true, CommandTimeoutSeconds = 1 },
            NullLogger<SqlServerCommitRetentionStartupValidator>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => validator.StartAsync(CancellationToken.None));

        Assert.Contains("connection configuration is invalid", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, exception.ToString(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public void Program_RegistersRetentionValidatorBeforeAllRetentionConsumersAndJobRecovery()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Program.cs"));
        var projectLockValidator = RequiredIndexOf(
            source,
            "builder.Services.AddHostedService<SqlServerProjectLockStartupValidator>();");
        var retentionValidator = RequiredIndexOf(
            source,
            "builder.Services.AddHostedService<SqlServerCommitRetentionStartupValidator>();");
        var approvalReaper = RequiredIndexOf(
            source,
            "builder.Services.AddHostedService<CommandApprovalExpiryReaper>();");
        var retentionReaper = RequiredIndexOf(
            source,
            "builder.Services.AddHostedService<RetainedGitReferenceReaper>();");
        var jobManager = RequiredIndexOf(
            source,
            "builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentJobManager>());");

        Assert.True(projectLockValidator < retentionValidator);
        Assert.True(retentionValidator < approvalReaper);
        Assert.True(retentionValidator < retentionReaper);
        Assert.True(retentionReaper < jobManager);
    }

    [Fact]
    public void SchemaSource_DefinesExactRetentionTableProceduresAndLeastPrivilegeBoundary()
    {
        var schema = ReadSchema();

        foreach (var fragment in new[]
                 {
                     "CREATE TABLE agent.AgentRetainedGitReferences",
                     "LastFailureCode nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
                     "CONSTRAINT PK_AgentRetainedGitReferences PRIMARY KEY CLUSTERED (RetentionId)",
                     "UNIQUE NONCLUSTERED (WorkspaceId, WorkspaceGeneration)",
                     "ON agent.AgentRetainedGitReferences(Status, NextAttemptAt, RetentionId)",
                     "RepositoryIdentity NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2",
                     "PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(31) + NCHAR(127) + N']%'",
                     "LEN(ReferenceName) BETWEEN 12 AND 768",
                     "LOWER(ReferenceName) NOT LIKE N'%.lock' COLLATE Latin1_General_100_BIN2",
                     "ExpectedObjectId NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2",
                     "GRANT VIEW DEFINITION ON SCHEMA::agent TO coding_agent_runtime;"
                 })
        {
            Assert.Contains(fragment, schema, StringComparison.Ordinal);
        }

        var normalizedSchema = string.Join(
            ' ',
            schema.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(
            "DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP " +
            "ON OBJECT::agent.AgentRetainedGitReferences TO coding_agent_runtime",
            normalizedSchema,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP " +
            "ON OBJECT::agent.AgentRetainedGitReferences TO coding_agent_runtime",
            normalizedSchema,
            StringComparison.OrdinalIgnoreCase);

        foreach (var procedure in SqlServerCommitRetentionContractValidator.RequiredProcedures)
        {
            Assert.Contains(
                $"CREATE OR ALTER PROCEDURE agent.{procedure}",
                schema,
                StringComparison.Ordinal);
            Assert.Contains(
                $"GRANT EXECUTE ON OBJECT::agent.{procedure} TO coding_agent_runtime;",
                schema,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SchemaSource_DefinesExactRecoveryEvidenceAuthorityAndRoleBoundary()
    {
        var schema = ReadSchema();

        foreach (var fragment in new[]
                 {
                     "CREATE TABLE agent.AgentRetainedGitReferenceRecoveries",
                     "CONSTRAINT PK_AgentRetainedGitReferenceRecoveries PRIMARY KEY CLUSTERED (RecoveryId)",
                     "CONSTRAINT UQ_AgentRetainedGitReferenceRecoveries_RetentionRevision",
                     "UNIQUE NONCLUSTERED (RetentionId, ExpectedRevision)",
                     "CONSTRAINT FK_AgentRetainedGitReferenceRecoveries_Retention FOREIGN KEY (RetentionId)",
                     "CREATE OR ALTER TRIGGER agent.TR_AgentRetainedGitReferenceRecoveries_Immutable",
                     "AFTER UPDATE, DELETE",
                     "THROW 51430",
                     "CREATE ROLE coding_agent_commit_retention_operator AUTHORIZATION dbo",
                     "CREATE ROLE coding_agent_commit_retention_auditor AUTHORIZATION dbo",
                     "TO coding_agent_commit_retention_operator;",
                     "TO coding_agent_commit_retention_auditor;",
                     "ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_runtime;",
                     "ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_commit_retention_operator;",
                     "GRANT SELECT ON OBJECT::agent.AgentRetainedGitReferenceRecoveries",
                     "DENY EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery TO coding_agent_runtime;",
                     "DENY EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery TO coding_agent_runtime;"
                 })
        {
            Assert.Contains(fragment, schema, StringComparison.Ordinal);
        }

        var normalizedSchema = string.Join(
            ' ',
            schema.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(
            "DENY SELECT, INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP " +
            "ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_runtime",
            normalizedSchema,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP " +
            "ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_runtime",
            normalizedSchema,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP " +
            "ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_commit_retention_auditor",
            normalizedSchema,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "DENY INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP " +
            "ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_commit_retention_auditor",
            normalizedSchema,
            StringComparison.OrdinalIgnoreCase);

        foreach (var procedure in SqlServerCommitRetentionRecoveryContractValidator.RequiredProcedures)
        {
            Assert.Contains($"CREATE OR ALTER PROCEDURE agent.{procedure}", schema, StringComparison.Ordinal);
            Assert.Contains(
                $"GRANT EXECUTE ON OBJECT::agent.{procedure}",
                schema,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SchemaSource_RecoveryProcedureDefinitionsMatchReviewedContract()
    {
        var definitions = ExtractProcedureDefinitions(ReadSchema());

        foreach (var procedure in SqlServerCommitRetentionRecoveryContractValidator.RequiredProcedures)
        {
            Assert.True(definitions.TryGetValue(procedure, out var definition), $"Missing {procedure} definition.");
            Assert.Empty(SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(
                procedure,
                definition));
        }
    }

    [Fact]
    public void RecoveryValidatorSource_FailsClosedOnImplicitBehaviorAndUnexpectedRecoveryObjects()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "CommitRetention",
            "SqlServerCommitRetentionRecoveryContractValidator.cs"));

        foreach (var fragment in new[]
                 {
                     "RequiredColumns",
                     "RequiredIndexes",
                     "RequiredChecks",
                     "is_user_defined",
                     "is_computed",
                     "is_identity",
                     "generated_always_type",
                     "is_hidden",
                     "is_masked",
                     "is_filestream",
                     "is_sparse",
                     "is_column_set",
                     "encryption_type",
                     "default_object_id",
                     "rule_object_id",
                     "sys.default_constraints",
                     "sys.foreign_keys",
                     "sys.triggers",
                     "sys.trigger_events",
                     "execute_as_principal_id",
                     "THROW51430",
                     "unexpected RECOVERY_OBJECT:",
                     "unexpected RECOVERY_PROCEDURE:",
                     "unexpected COLUMN:",
                     "unexpected INDEX:",
                     "unexpected CHECK_CONSTRAINT:",
                     "unexpected FOREIGN_KEY:",
                     "unexpected TRIGGER:",
                     "HAS_PERMS_BY_NAME",
                     "includeColumnPermissions"
                 })
        {
            Assert.Contains(fragment, source, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("sys.database_permissions", source, StringComparison.Ordinal);
        Assert.True(
            RequiredIndexOf(source, "await ValidateTriggerAsync") <
            RequiredIndexOf(source, "await ValidateRuntimePermissionsAsync"));
    }
    [Fact]
    public void SchemaSource_ExistingFailureCodeDriftFailsClosedWithoutImplicitAlter()
    {
        var schema = ReadSchema();

        Assert.Contains(
            "AgentRetainedGitReferences.LastFailureCode schema drift requires an approved manual migration",
            schema,
            StringComparison.Ordinal);
        Assert.Contains("THROW 51420", schema, StringComparison.Ordinal);
        Assert.Contains("c.collation_name = N'Latin1_General_100_BIN2'", schema, StringComparison.Ordinal);
        Assert.Contains("ty.is_user_defined = 0", schema, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ALTER TABLE agent.AgentRetainedGitReferences ALTER COLUMN LastFailureCode",
            schema,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatorSource_RejectsImplicitColumnBehaviorAndUnexpectedTableObjects()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "CommitRetention",
            "SqlServerCommitRetentionStartupValidator.cs"));

        foreach (var fragment in new[]
                 {
                     "ty.is_user_defined",
                     "c.is_computed",
                     "c.is_identity",
                     "c.is_rowguidcol",
                     "c.generated_always_type",
                     "c.is_hidden",
                     "c.is_masked",
                     "c.is_filestream",
                     "c.is_sparse",
                     "c.is_column_set",
                     "c.encryption_type",
                     "c.default_object_id",
                     "c.rule_object_id",
                     "sys.triggers",
                     "sys.default_constraints",
                     "unexpected TRIGGER:",
                     "unexpected DEFAULT_CONSTRAINT:",
                     "RequiredIndexes.Select",
                     "RequiredChecks.Select",
                     "RequiredForeignKeys.Select"
                 })
        {
            Assert.Contains(fragment, source, StringComparison.Ordinal);
        }

        Assert.True(
            RequiredIndexOf(source, "await ValidateTableSideEffectsAsync") <
            RequiredIndexOf(source, "await ValidateProceduresAsync"));
    }

    [Fact]
    public void SchemaSource_ProcedureDefinitionsMatchReviewedContractWithoutDynamicSqlOrImpersonation()
    {
        var definitions = ExtractProcedureDefinitions(ReadSchema());

        foreach (var procedure in SqlServerCommitRetentionContractValidator.RequiredProcedures)
        {
            Assert.True(definitions.TryGetValue(procedure, out var definition), $"Missing {procedure} definition.");
            Assert.Empty(SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(
                procedure,
                definition));
        }
    }

    [Fact]
    public void ProcedureContract_RejectsMetadataOrInlineExecuteAsAndDynamicSql()
    {
        var definitions = ExtractProcedureDefinitions(ReadSchema());
        const string procedure = "GetRetainedGitReferenceHealth";
        var definition = definitions[procedure];

        var metadataErrors = SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(
            procedure,
            definition,
            executeAsPrincipalId: 1);
        var inlineErrors = SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(
            procedure,
            definition.Replace("AS\nBEGIN", "WITH EXECUTE AS OWNER\nAS\nBEGIN", StringComparison.Ordinal));
        var dynamicErrors = SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(
            procedure,
            definition + "\nEXEC(N'SELECT 1');\n");

        Assert.Contains(metadataErrors, error => error.Contains("execute as CALLER", StringComparison.Ordinal));
        Assert.Contains(inlineErrors, error => error.Contains("must not use EXECUTE AS", StringComparison.Ordinal));
        Assert.Contains(dynamicErrors, error => error.Contains("must not use dynamic SQL", StringComparison.Ordinal));
    }

    [Fact]
    public void ProcedureContract_IgnoresExecuteTokensInsideCommentsAndStringLiterals()
    {
        var definitions = ExtractProcedureDefinitions(ReadSchema());
        const string procedure = "GetRetainedGitReferenceHealth";
        var definition = definitions[procedure] +
            "\n-- EXECUTE AS OWNER\n/* EXEC(@sql); */\nDECLARE @Diagnostic nvarchar(100) = N'EXEC sys.sp_executesql';\n";

        Assert.Empty(SqlServerCommitRetentionContractValidator.ValidateProcedureDefinition(
            procedure,
            definition));
    }

    [SqlServerConfiguredFact]
    public async Task CleanSchema_IsAcceptedForRuntimeRoleAndOwnershipChainingRemainsUsable()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(ReadSchema());
        var userName = NewUserName();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await CreateRuntimeUserAsync(connection, userName);
        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            await SqlServerCommitRetentionContractValidator.ValidateAsync(connection, 15);
            await ExecuteAsync(
                connection,
                "DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME(); " +
                "EXEC agent.GetRetainedGitReferenceHealth @Now=@Now, @ReadyCountLimit=100;");
            var directRead = await Assert.ThrowsAsync<SqlException>(
                () => ExecuteAsync(
                    connection,
                    "SELECT TOP (1) RetentionId FROM agent.AgentRetainedGitReferences;"));
            Assert.Equal(229, directRead.Number);
            var recoveryRead = await Assert.ThrowsAsync<SqlException>(
                () => ExecuteAsync(
                    connection,
                    "SELECT TOP (1) RecoveryId FROM agent.AgentRetainedGitReferenceRecoveries;"));
            Assert.Equal(229, recoveryRead.Number);
            var recoveryExecute = await Assert.ThrowsAsync<SqlException>(
                () => ExecuteAsync(connection, "EXEC agent.GetRetainedGitReferenceForRecovery;"));
            Assert.Equal(229, recoveryExecute.Number);
        }
        finally
        {
            if (impersonating)
                await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlUtf8SourceLockDigest_MatchesSharedApplicationContract()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(ReadSchema());
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        foreach (var sourceIdentity in new[]
                 {
                     "github:organization/repository:production",
                     "源代码/共享仓库/生产分支"
                 })
        {
            var canonical = SourceMutationIdentity.Normalize(sourceIdentity);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 15;
            command.CommandText = """
                SELECT N'coding-agent:source:v2:' +
                    CONVERT(nvarchar(64), LOWER(CONVERT(varchar(64), HASHBYTES(
                        'SHA2_256',
                        CONVERT(varbinary(max), CONVERT(varchar(max),
                            (N'explicit' + NCHAR(0) + @SourceLockIdentity)
                                COLLATE Latin1_General_100_BIN2_UTF8))), 2)));
                """;
            command.Parameters.Add(new SqlParameter("@SourceLockIdentity", SqlDbType.NVarChar, 512)
            { Value = canonical });

            var actual = Assert.IsType<string>(await command.ExecuteScalarAsync());
            Assert.Equal(SourceMutationLockResource.CreateExplicit(canonical), actual);
        }
    }
    [SqlServerConfiguredTheory]
    [MemberData(nameof(SqlContractDrifts))]
    public async Task Validator_RejectsSchemaProcedureAndPermissionDrift(
        string driftSql,
        string expectedMessage)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(ReadSchema());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ValidateAsRuntimeAsync(connectionString, driftSql));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task Validator_RejectsColumnLevelTablePermissionEscape()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(ReadSchema());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ValidateAsRuntimeAsync(
                connectionString,
                "GRANT SELECT ON OBJECT::agent.AgentRetainedGitReferences (RetentionId) " +
                "TO coding_agent_runtime;"));

        Assert.Contains("PERMISSION:agent.AgentRetainedGitReferences:SELECT", exception.Message, StringComparison.Ordinal);
        Assert.Contains("actual granted", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Validator_RejectsRecoveryColumnLevelPermissionEscape()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(ReadSchema());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ValidateAsRuntimeAsync(
                connectionString,
                "GRANT SELECT ON OBJECT::agent.AgentRetainedGitReferenceRecoveries (RecoveryId) " +
                "TO coding_agent_runtime;"));

        Assert.Contains(
            "PERMISSION:agent.AgentRetainedGitReferenceRecoveries:SELECT",
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains("actual granted", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task RecoveryRoles_ExposeOnlyReviewedOperatorAndAuditorAuthority()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(ReadSchema());
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var operatorUser = "retention_operator_" + Guid.NewGuid().ToString("N");
        var auditorUser = "retention_auditor_" + Guid.NewGuid().ToString("N");
        var approvalUser = "retention_approval_" + Guid.NewGuid().ToString("N");
        try
        {
            await CreateRoleUserAsync(connection, operatorUser, "coding_agent_commit_retention_operator");
            await CreateRoleUserAsync(connection, auditorUser, "coding_agent_commit_retention_auditor");
            await CreateRoleUserAsync(connection, approvalUser, "coding_agent_command_approval_operator");

            await AssertPermissionAsync(connection, operatorUser, "agent.GetRetainedGitReferenceForRecovery", "EXECUTE", 1);
            await AssertPermissionAsync(connection, operatorUser, "agent.RecordRetainedGitReferenceRecovery", "EXECUTE", 1);
            await AssertPermissionAsync(connection, operatorUser, "agent.AgentRetainedGitReferenceRecoveries", "SELECT", 0);
            await AssertPermissionAsync(connection, operatorUser, "agent.RegisterRetainedGitReference", "EXECUTE", 0);

            await AssertPermissionAsync(connection, auditorUser, "agent.AgentRetainedGitReferenceRecoveries", "SELECT", 1);
            await AssertPermissionAsync(connection, auditorUser, "agent.AgentRetainedGitReferenceRecoveries", "INSERT", 0);
            await AssertPermissionAsync(connection, auditorUser, "agent.GetRetainedGitReferenceForRecovery", "EXECUTE", 0);
            await AssertPermissionAsync(connection, auditorUser, "agent.RecordRetainedGitReferenceRecovery", "EXECUTE", 0);

            await AssertPermissionAsync(connection, approvalUser, "agent.AgentRetainedGitReferenceRecoveries", "SELECT", 0);
            await AssertPermissionAsync(connection, approvalUser, "agent.GetRetainedGitReferenceForRecovery", "EXECUTE", 0);
            await AssertPermissionAsync(connection, approvalUser, "agent.RecordRetainedGitReferenceRecovery", "EXECUTE", 0);
        }
        finally
        {
            await DropRoleUserAsync(connection, operatorUser, "coding_agent_commit_retention_operator");
            await DropRoleUserAsync(connection, auditorUser, "coding_agent_commit_retention_auditor");
            await DropRoleUserAsync(connection, approvalUser, "coding_agent_command_approval_operator");
        }
    }
    public static IEnumerable<object[]> SqlContractDrifts()
    {
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferences DROP CONSTRAINT CK_AgentRetainedGitReferences_Lifecycle; " +
            "ALTER TABLE agent.AgentRetainedGitReferences ALTER COLUMN LastFailureCode " +
            "nvarchar(128) COLLATE SQL_Latin1_General_CP1_CI_AS NULL;",
            "LastFailureCode"
        ];
        yield return
        [
            "DROP INDEX IX_AgentRetainedGitReferences_Ready ON agent.AgentRetainedGitReferences;",
            "IX_AgentRetainedGitReferences_Ready"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferences NOCHECK CONSTRAINT CK_AgentRetainedGitReferences_Status;",
            "CK_AgentRetainedGitReferences_Status"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferences DROP CONSTRAINT FK_AgentRetainedGitReferences_RunAttempt;",
            "FK_AgentRetainedGitReferences_RunAttempt"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferences ADD CONSTRAINT " +
            "DF_AgentRetainedGitReferences_Unexpected DEFAULT (0) FOR AttemptCount;",
            "unexpected DEFAULT_CONSTRAINT:agent.AgentRetainedGitReferences." +
            "DF_AgentRetainedGitReferences_Unexpected"
        ];
        yield return
        [
            "CREATE TRIGGER agent.TR_AgentRetainedGitReferences_Unexpected " +
            "ON agent.AgentRetainedGitReferences AFTER INSERT AS BEGIN SET NOCOUNT ON; END;",
            "unexpected TRIGGER:agent.AgentRetainedGitReferences." +
            "TR_AgentRetainedGitReferences_Unexpected"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferences DROP CONSTRAINT " +
            "CK_AgentRetainedGitReferences_Lifecycle; " +
            "ALTER TABLE agent.AgentRetainedGitReferences DROP COLUMN LastFailureCode; " +
            "ALTER TABLE agent.AgentRetainedGitReferences ADD LastFailureCode AS " +
            "(CONVERT(nvarchar(128), NULL) COLLATE Latin1_General_100_BIN2) PERSISTED;",
            "computed=True"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferences DROP CONSTRAINT " +
            "CK_AgentRetainedGitReferences_Lifecycle; " +
            "ALTER TABLE agent.AgentRetainedGitReferences DROP COLUMN LastFailureCode; " +
            "CREATE TYPE agent.RetentionFailureCode FROM nvarchar(128) NULL; " +
            "ALTER TABLE agent.AgentRetainedGitReferences ADD " +
            "LastFailureCode agent.RetentionFailureCode NULL;",
            "user_defined=True"
        ];
        yield return
        [
            "CREATE NONCLUSTERED INDEX IX_AgentRetainedGitReferences_Unexpected " +
            "ON agent.AgentRetainedGitReferences(JobId);",
            "unexpected INDEX:agent.AgentRetainedGitReferences.IX_AgentRetainedGitReferences_Unexpected"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferences ADD CONSTRAINT " +
            "CK_AgentRetainedGitReferences_Unexpected CHECK (AttemptCount < 2147483647);",
            "unexpected CHECK_CONSTRAINT:agent.AgentRetainedGitReferences." +
            "CK_AgentRetainedGitReferences_Unexpected"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferences ADD CONSTRAINT " +
            "FK_AgentRetainedGitReferences_Unexpected FOREIGN KEY (JobId) " +
            "REFERENCES agent.AgentJobs(JobId);",
            "unexpected FOREIGN_KEY:agent.AgentRetainedGitReferences." +
            "FK_AgentRetainedGitReferences_Unexpected"
        ];
        yield return
        [
            "DROP PROCEDURE agent.CompleteRetainedGitReferenceDeletion;",
            "CompleteRetainedGitReferenceDeletion"
        ];
        yield return
        [
            "ALTER PROCEDURE agent.GetRetainedGitReferenceHealth " +
            "@Now datetimeoffset(7), @ReadyCountLimit int WITH EXECUTE AS OWNER AS " +
            "BEGIN SET NOCOUNT ON; SELECT 0 AS ReadyCount, 0 AS ManualRecoveryCount, " +
            "CAST(NULL AS datetimeoffset(7)) AS OldestReadyAt, SYSUTCDATETIME() AS ObservedAt; END;",
            "execute as CALLER"
        ];
        yield return
        [
            "ALTER PROCEDURE agent.GetRetainedGitReferenceHealth " +
            "@Now datetimeoffset(7), @ReadyCountLimit int AS " +
            "BEGIN DECLARE @Sql nvarchar(100) = N'SELECT 1'; EXEC(@Sql); END;",
            "dynamic SQL"
        ];
        yield return
        [
            "REVOKE EXECUTE ON OBJECT::agent.GetRetainedGitReferenceHealth FROM coding_agent_runtime;",
            "PERMISSION:agent.GetRetainedGitReferenceHealth:EXECUTE"
        ];
        yield return
        [
            "REVOKE SELECT ON OBJECT::agent.AgentRetainedGitReferences FROM coding_agent_runtime; " +
            "GRANT SELECT ON OBJECT::agent.AgentRetainedGitReferences TO coding_agent_runtime;",
            "PERMISSION:agent.AgentRetainedGitReferences:SELECT"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferenceRecoveries ADD UnexpectedColumn int NULL;",
            "unexpected COLUMN:agent.AgentRetainedGitReferenceRecoveries.UnexpectedColumn"
        ];
        yield return
        [
            "CREATE NONCLUSTERED INDEX IX_AgentRetainedGitReferenceRecoveries_Unexpected " +
            "ON agent.AgentRetainedGitReferenceRecoveries(JobId);",
            "unexpected INDEX:agent.AgentRetainedGitReferenceRecoveries.IX_AgentRetainedGitReferenceRecoveries_Unexpected"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferenceRecoveries NOCHECK CONSTRAINT " +
            "CK_AgentRetainedGitReferenceRecoveries_Time;",
            "CK_AgentRetainedGitReferenceRecoveries_Time"
        ];
        yield return
        [
            "ALTER TABLE agent.AgentRetainedGitReferenceRecoveries DROP CONSTRAINT " +
            "FK_AgentRetainedGitReferenceRecoveries_Retention;",
            "FK_AgentRetainedGitReferenceRecoveries_Retention"
        ];
        yield return
        [
            "DISABLE TRIGGER agent.TR_AgentRetainedGitReferenceRecoveries_Immutable " +
            "ON agent.AgentRetainedGitReferenceRecoveries;",
            "TR_AgentRetainedGitReferenceRecoveries_Immutable"
        ];
        yield return
        [
            "CREATE TRIGGER agent.TR_AgentRetainedGitReferenceRecoveries_Unexpected " +
            "ON agent.AgentRetainedGitReferenceRecoveries AFTER INSERT AS BEGIN SET NOCOUNT ON; END;",
            "unexpected TRIGGER:agent.AgentRetainedGitReferenceRecoveries." +
            "TR_AgentRetainedGitReferenceRecoveries_Unexpected"
        ];
        yield return
        [
            "ALTER PROCEDURE agent.GetRetainedGitReferenceForRecovery AS " +
            "BEGIN DECLARE @Sql nvarchar(100) = N'SELECT 1'; EXEC(@Sql); END;",
            "PROCEDURE:agent.GetRetainedGitReferenceForRecovery"
        ];
        yield return
        [
            "REVOKE EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery " +
            "FROM coding_agent_runtime; GRANT EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery " +
            "TO coding_agent_runtime;",
            "PERMISSION:agent.GetRetainedGitReferenceForRecovery:EXECUTE"
        ];
        yield return
        [
            "REVOKE SELECT ON OBJECT::agent.AgentRetainedGitReferenceRecoveries " +
            "FROM coding_agent_runtime; GRANT SELECT ON OBJECT::agent.AgentRetainedGitReferenceRecoveries " +
            "TO coding_agent_runtime;",
            "PERMISSION:agent.AgentRetainedGitReferenceRecoveries:SELECT"
        ];
        yield return
        [
            "CREATE TABLE agent.AgentRetainedGitReferenceRecoveriesShadow(Id int NOT NULL);",
            "unexpected RECOVERY_OBJECT:agent.AgentRetainedGitReferenceRecoveriesShadow"
        ];
    }

    private async Task ValidateAsRuntimeAsync(string connectionString, string driftSql)
    {
        var userName = NewUserName();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await CreateRuntimeUserAsync(connection, userName);
        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, driftSql.Replace("{USER}", userName, StringComparison.Ordinal));
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;
            await SqlServerCommitRetentionContractValidator.ValidateAsync(connection, 15);
        }
        finally
        {
            if (impersonating)
                await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    private static async Task AssertPermissionAsync(
        SqlConnection connection,
        string userName,
        string securable,
        string permission,
        int expected)
    {
        await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 15;
            command.CommandText =
                "SELECT CONVERT(int, HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission));";
            command.Parameters.Add(new SqlParameter("@Securable", SqlDbType.NVarChar, 776)
            { Value = securable });
            command.Parameters.Add(new SqlParameter("@Permission", SqlDbType.NVarChar, 60)
            { Value = permission });
            Assert.Equal(expected, Assert.IsType<int>(await command.ExecuteScalarAsync()));
        }
        finally
        {
            await ExecuteAsync(connection, "REVERT;");
        }
    }

    private static async Task CreateRoleUserAsync(
        SqlConnection connection,
        string userName,
        string roleName) =>
        await ExecuteAsync(
            connection,
            $"CREATE USER [{userName}] WITHOUT LOGIN; ALTER ROLE [{roleName}] ADD MEMBER [{userName}];");

    private static async Task DropRoleUserAsync(
        SqlConnection connection,
        string userName,
        string roleName) =>
        await ExecuteAsync(
            connection,
            $"IF DATABASE_PRINCIPAL_ID(N'{userName}') IS NOT NULL BEGIN " +
            $"IF IS_ROLEMEMBER(N'{roleName}', N'{userName}') = 1 " +
            $"ALTER ROLE [{roleName}] DROP MEMBER [{userName}]; DROP USER [{userName}]; END;");
    private static async Task CreateRuntimeUserAsync(SqlConnection connection, string userName) =>
        await ExecuteAsync(
            connection,
            $"CREATE USER [{userName}] WITHOUT LOGIN; ALTER ROLE [coding_agent_runtime] ADD MEMBER [{userName}];");

    private static async Task DropRuntimeUserAsync(SqlConnection connection, string userName) =>
        await ExecuteAsync(
            connection,
            $"IF DATABASE_PRINCIPAL_ID(N'{userName}') IS NOT NULL BEGIN " +
            $"ALTER ROLE [coding_agent_runtime] DROP MEMBER [{userName}]; DROP USER [{userName}]; END;");

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 30;
        await command.ExecuteNonQueryAsync();
    }

    private static IReadOnlyDictionary<string, string> ExtractProcedureDefinitions(string schema)
    {
        var matches = Regex.Matches(
            schema,
            @"(?ms)^CREATE OR ALTER PROCEDURE\s+agent\.(?<name>[A-Za-z0-9_]+)\b.*?^GO\s*$",
            RegexOptions.CultureInvariant);
        return matches.ToDictionary(
            match => match.Groups["name"].Value,
            match => match.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    private static int RequiredIndexOf(string value, string fragment)
    {
        var index = value.IndexOf(fragment, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Required source fragment was not found: {fragment}");
        return index;
    }

    private static string ReadSchema() =>
        File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());

    private static string NewUserName() => "retention_runtime_" + Guid.NewGuid().ToString("N");

    private sealed class ThrowingConfiguration : IConfiguration
    {
        public string? this[string key]
        {
            get => throw new InvalidOperationException("Configuration was read while retention was disabled.");
            set => throw new InvalidOperationException("Configuration was written while retention was disabled.");
        }

        public IEnumerable<IConfigurationSection> GetChildren() =>
            throw new InvalidOperationException("Configuration was read while retention was disabled.");

        public IChangeToken GetReloadToken() =>
            throw new InvalidOperationException("Configuration was read while retention was disabled.");

        public IConfigurationSection GetSection(string key) =>
            throw new InvalidOperationException("Configuration was read while retention was disabled.");
    }
}
