using System.Collections;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Journal;
using CodingAgent.Api.Security;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed partial class SqlServerActionJournalSchemaValidatorTests(SqlServerAgentJobStoreDatabase database)
{
    // Explicit test project identity; never a production/global default or a lease-derived scope.
    private static readonly string TestProjectScopeSha256 = SourceMutationIdentity.ComputeDigest(
        "test:sqlserver-action-journal-schema");

    [Fact]
    public void RequiredAgentJobDecisionIdempotencyContract_IsExactAndFailClosed()
    {
        var validatorType = GetValidatorType();
        var tables = Assert.IsType<string[]>(validatorType.GetField(
            "RequiredTables",
            BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        Assert.Contains("AgentJobs", tables, StringComparer.Ordinal);
        Assert.Contains("AgentJobDecisionIdempotencyLedger", tables, StringComparer.Ordinal);

        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Where(value =>
                GetProperty<string>(value, "Table") == "AgentJobs" &&
                GetProperty<string>(value, "Column").StartsWith(
                    "DecisionIdempotency",
                    StringComparison.Ordinal))
            .Select(value => (
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Scale: GetProperty<byte>(value, "Scale"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Identity: GetProperty<bool>(value, "Identity"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .ToArray();
        Assert.Equal(
            new (string Column, string Type, short MaxLength, byte Scale, bool Nullable,
                bool Identity, string? Collation)[]
            {
                ("DecisionIdempotencyKeyHash", "char", 64, 0, true, false,
                    "Latin1_General_100_BIN2"),
                ("DecisionIdempotencyRequestHash", "char", 64, 0, true, false,
                    "Latin1_General_100_BIN2")
            },
            columns);

        var ledgerColumns = GetStaticValues(validatorType, "RequiredColumns")
            .Where(value => GetProperty<string>(value, "Table") == "AgentJobDecisionIdempotencyLedger")
            .Select(value => (
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Scale: GetProperty<byte>(value, "Scale"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .ToArray();
        Assert.Equal(
            new (string Column, string Type, short MaxLength, byte Scale, bool Nullable,
                string? Collation)[]
            {
                ("DecisionIdempotencyKeyHash", "char", 64, 0, false, "Latin1_General_100_BIN2"),
                ("JobId", "uniqueidentifier", 16, 0, false, null),
                ("TenantIdSha256", "char", 64, 0, false, "Latin1_General_100_BIN2"),
                ("PrincipalIdSha256", "char", 64, 0, false, "Latin1_General_100_BIN2"),
                ("DecisionIdempotencyRequestHash", "char", 64, 0, false, "Latin1_General_100_BIN2"),
                ("RetryGeneration", "int", 4, 0, false, null),
                ("DecisionOperationId", "uniqueidentifier", 16, 0, true, null),
                ("CreatedAt", "datetimeoffset", 10, 7, false, null)
            },
            ledgerColumns);

        var index = Assert.Single(
            GetStaticValues(validatorType, "RequiredIndexes"),
            value => GetProperty<string>(value, "Table") == "AgentJobs" &&
                     GetProperty<string>(value, "Name") ==
                     "UX_AgentJobs_DecisionIdempotencyKeyHash");
        Assert.True(GetProperty<bool>(index, "Unique"));
        Assert.False(GetProperty<bool>(index, "PrimaryKey"));
        Assert.Equal((byte)2, GetProperty<byte>(index, "Type"));
        Assert.True(GetProperty<bool>(index, "HasFilter"));
        Assert.Equal(["DecisionIdempotencyKeyHash"], GetProperty<string[]>(index, "KeyColumns"));
        Assert.Equal([false], GetProperty<bool[]>(index, "DescendingKeys"));
        Assert.Equal(
            ["DecisionIdempotencyRequestHash", "JobId", "TenantIdSha256", "PrincipalIdSha256"],
            GetProperty<string[]>(index, "IncludedColumns"));
        Assert.Equal(
            NormalizePredicate("DecisionIdempotencyKeyHash IS NOT NULL"),
            GetNullableStringProperty(index, "NormalizedFilterDefinition"));

        var check = Assert.Single(
            GetStaticValues(validatorType, "RequiredChecks"),
            value => GetProperty<string>(value, "Table") == "AgentJobs" &&
                     GetProperty<string>(value, "Name") ==
                     "CK_AgentJobs_DecisionIdempotencyPair");
        Assert.Equal(
            NormalizePredicate("""
                DecisionIdempotencyKeyHash IS NULL AND DecisionIdempotencyRequestHash IS NULL OR
                DecisionIdempotencyKeyHash IS NOT NULL AND
                DecisionIdempotencyRequestHash IS NOT NULL AND
                LEN(DecisionIdempotencyKeyHash) = (64) AND
                NOT DecisionIdempotencyKeyHash LIKE ('%[^0-9a-f]%') COLLATE Latin1_General_100_BIN2 AND
                LEN(DecisionIdempotencyRequestHash) = (64) AND
                NOT DecisionIdempotencyRequestHash LIKE ('%[^0-9a-f]%') COLLATE Latin1_General_100_BIN2
                """),
            GetProperty<string>(check, "NormalizedDefinition"));

        var ledgerIndexes = GetStaticValues(validatorType, "RequiredIndexes")
            .Where(value => GetProperty<string>(value, "Table") == "AgentJobDecisionIdempotencyLedger")
            .ToArray();
        Assert.Collection(
            ledgerIndexes,
            primaryKey =>
            {
                Assert.Equal("PK_AgentJobDecisionIdempotencyLedger", GetProperty<string>(primaryKey, "Name"));
                Assert.True(GetProperty<bool>(primaryKey, "Unique"));
                Assert.True(GetProperty<bool>(primaryKey, "PrimaryKey"));
                Assert.Equal((byte)1, GetProperty<byte>(primaryKey, "Type"));
                Assert.False(GetProperty<bool>(primaryKey, "HasFilter"));
                Assert.Equal(["DecisionIdempotencyKeyHash"], GetProperty<string[]>(primaryKey, "KeyColumns"));
            },
            generation =>
            {
                Assert.Equal(
                    "UX_AgentJobDecisionIdempotencyLedger_JobGeneration",
                    GetProperty<string>(generation, "Name"));
                Assert.True(GetProperty<bool>(generation, "Unique"));
                Assert.False(GetProperty<bool>(generation, "PrimaryKey"));
                Assert.False(GetProperty<bool>(generation, "HasFilter"));
                Assert.Equal(["JobId", "RetryGeneration"], GetProperty<string[]>(generation, "KeyColumns"));
            },
            operation =>
            {
                Assert.Equal(
                    "UX_AgentJobDecisionIdempotencyLedger_JobOperation",
                    GetProperty<string>(operation, "Name"));
                Assert.True(GetProperty<bool>(operation, "Unique"));
                Assert.True(GetProperty<bool>(operation, "HasFilter"));
                Assert.Equal(["JobId", "DecisionOperationId"], GetProperty<string[]>(operation, "KeyColumns"));
                Assert.Equal(
                    NormalizePredicate("DecisionOperationId IS NOT NULL"),
                    GetNullableStringProperty(operation, "NormalizedFilterDefinition"));
            });

        var ledgerChecks = GetStaticValues(validatorType, "RequiredChecks")
            .Where(value => GetProperty<string>(value, "Table") == "AgentJobDecisionIdempotencyLedger")
            .ToArray();
        Assert.Collection(
            ledgerChecks,
            identity =>
            {
                Assert.Equal("CK_AgentJobDecisionIdempotencyLedger_Identity", GetProperty<string>(identity, "Name"));
                Assert.Equal(
                    NormalizePredicate("""
                        JobId <> '00000000-0000-0000-0000-000000000000' AND
                        RetryGeneration >= 0 AND
                        LEN(DecisionIdempotencyKeyHash) = 64 AND
                        DecisionIdempotencyKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
                        LEN(DecisionIdempotencyRequestHash) = 64 AND
                        DecisionIdempotencyRequestHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
                        LEN(TenantIdSha256) = 64 AND
                        TenantIdSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
                        LEN(PrincipalIdSha256) = 64 AND
                        PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                        """),
                    GetProperty<string>(identity, "NormalizedDefinition"));
            },
            operation =>
            {
                Assert.Equal("CK_AgentJobDecisionIdempotencyLedger_Operation", GetProperty<string>(operation, "Name"));
                Assert.Equal(
                    NormalizePredicate("""
                        (RetryGeneration = 0 AND DecisionOperationId IS NULL) OR
                        (DecisionOperationId IS NOT NULL AND
                         DecisionOperationId <> '00000000-0000-0000-0000-000000000000')
                        """),
                    GetProperty<string>(operation, "NormalizedDefinition"));
            });

        var ledgerForeignKey = Assert.Single(
            GetStaticValues(validatorType, "RequiredForeignKeys"),
            value => GetProperty<string>(value, "Table") == "AgentJobDecisionIdempotencyLedger");
        Assert.Equal(
            "FK_AgentJobDecisionIdempotencyLedger_AgentJobs",
            GetProperty<string>(ledgerForeignKey, "Name"));
        Assert.Equal(["JobId"], GetProperty<string[]>(ledgerForeignKey, "ParentColumns"));
        Assert.Equal("agent", GetProperty<string>(ledgerForeignKey, "ReferencedSchema"));
        Assert.Equal("AgentJobs", GetProperty<string>(ledgerForeignKey, "ReferencedTable"));
        Assert.Equal(["JobId"], GetProperty<string[]>(ledgerForeignKey, "ReferencedColumns"));
        Assert.Equal((byte)1, GetProperty<byte>(ledgerForeignKey, "DeleteAction"));
        Assert.Equal((byte)0, GetProperty<byte>(ledgerForeignKey, "UpdateAction"));

        var procedures = Assert.IsType<string[]>(validatorType.GetField(
            "RequiredProcedures",
            BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        Assert.Contains("SubmitAgentJobDecision", procedures, StringComparer.Ordinal);
        var fragments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(
            validatorType.GetField(
                "RequiredProcedureDefinitionFragments",
                BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        var decisionFragments = fragments["SubmitAgentJobDecision"];
        foreach (var required in new[]
                 {
                     "@TenantIdSha256 char(64)",
                     "@PrincipalIdSha256 char(64)",
                     "@DecisionIdempotencyKeyHash char(64)",
                     "@DecisionIdempotencyRequestHash char(64)",
                     "@DecisionRetryGeneration int = NULL",
                     "@DecisionOperationId uniqueidentifier = NULL",
                     "FROM agent.AgentJobDecisionIdempotencyLedger WITH " +
                         "(UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobDecisionIdempotencyLedger))",
                     "FROM agent.AgentJobDecisionIdempotencyLedger WITH " +
                         "(UPDLOCK, HOLDLOCK, INDEX(UX_AgentJobDecisionIdempotencyLedger_JobGeneration))",
                     "FROM OPENJSON(@CurrentPayload, N'$.result.approval.decisionIdempotencyHistory')",
                     "FROM OPENJSON(@Payload, N'$.result.approval.decisionIdempotencyHistory')",
                     "@ExistingRequestHash = @DecisionIdempotencyRequestHash",
                     "AND TenantIdSha256 = @TenantIdSha256",
                     "AND PrincipalIdSha256 = @PrincipalIdSha256",
                     "@LedgerCount <> @LatestRetryGeneration + 1",
                     "@LatestDecisionOperationId IS NULL",
                     "@DecisionRetryGeneration <> @LedgerCount",
                     "AND Status = @AwaitingApprovalStatus",
                     "DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash",
                     "DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash",
                     "INSERT INTO agent.AgentJobDecisionIdempotencyLedger",
                     "THROW 51311",
                     "THROW 51312",
                     "THROW 51313",
                     "SELECT @Disposition AS Disposition",
                     "SELECT CAST(2 AS int) AS Disposition",
                     "SELECT CAST(3 AS int) AS Disposition",
                     "SELECT CAST(0 AS int) AS Disposition",
                     "ROLLBACK TRANSACTION"
                 })
            Assert.Contains(required, decisionFragments, StringComparer.Ordinal);

        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "SubmitAgentJobDecision");
        Assert.DoesNotContain("EXECUTE AS", procedure, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sp_executesql", procedure, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EXEC(", procedure, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsDecisionIdempotencyUniqueIndexDrift()
    {
        database.RequireAvailable();
        const string objectName =
            "INDEX:AgentJobs:UX_AgentJobs_DecisionIdempotencyKeyHash";

        var disabledConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            disabledConnection,
            "ALTER INDEX UX_AgentJobs_DecisionIdempotencyKeyHash " +
            "ON agent.AgentJobs DISABLE;");
        var disabled = await AssertSchemaRejectedAsync(disabledConnection);
        Assert.Contains(objectName, disabled.Message, StringComparison.Ordinal);

        var filterConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            filterConnection,
            """
            DROP INDEX UX_AgentJobs_DecisionIdempotencyKeyHash ON agent.AgentJobs;
            CREATE UNIQUE NONCLUSTERED INDEX UX_AgentJobs_DecisionIdempotencyKeyHash
                ON agent.AgentJobs(DecisionIdempotencyKeyHash)
                INCLUDE (DecisionIdempotencyRequestHash, JobId, TenantIdSha256, PrincipalIdSha256)
                WHERE DecisionIdempotencyRequestHash IS NOT NULL
                WITH (IGNORE_DUP_KEY = OFF);
            """);
        var filter = await AssertSchemaRejectedAsync(filterConnection);
        Assert.Contains(objectName, filter.Message, StringComparison.Ordinal);

        var nonUniqueConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            nonUniqueConnection,
            """
            DROP INDEX UX_AgentJobs_DecisionIdempotencyKeyHash ON agent.AgentJobs;
            CREATE NONCLUSTERED INDEX UX_AgentJobs_DecisionIdempotencyKeyHash
                ON agent.AgentJobs(DecisionIdempotencyKeyHash)
                INCLUDE (DecisionIdempotencyRequestHash, JobId, TenantIdSha256, PrincipalIdSha256)
                WHERE DecisionIdempotencyKeyHash IS NOT NULL;
            """);
        var nonUnique = await AssertSchemaRejectedAsync(nonUniqueConnection);
        Assert.Contains(objectName, nonUnique.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsDecisionIdempotencyCheckDrift()
    {
        database.RequireAvailable();
        const string constraint = "CK_AgentJobs_DecisionIdempotencyPair";
        const string objectName =
            "CHECK_CONSTRAINT:AgentJobs:CK_AgentJobs_DecisionIdempotencyPair";

        var disabledConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            disabledConnection,
            $"ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT {constraint};");
        var disabled = await AssertSchemaRejectedAsync(disabledConnection);
        Assert.Contains(objectName, disabled.Message, StringComparison.Ordinal);

        var untrustedConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            untrustedConnection,
            $"""
            ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT {constraint};
            ALTER TABLE agent.AgentJobs CHECK CONSTRAINT {constraint};
            """);
        var untrusted = await AssertSchemaRejectedAsync(untrustedConnection);
        Assert.Contains(objectName, untrusted.Message, StringComparison.Ordinal);

        var predicateConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            predicateConnection,
            $"""
            ALTER TABLE agent.AgentJobs DROP CONSTRAINT {constraint};
            ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT {constraint} CHECK
            (
                (DecisionIdempotencyKeyHash IS NULL AND DecisionIdempotencyRequestHash IS NULL) OR
                (DecisionIdempotencyKeyHash IS NOT NULL AND DecisionIdempotencyRequestHash IS NOT NULL)
            );
            ALTER TABLE agent.AgentJobs WITH CHECK CHECK CONSTRAINT {constraint};
            """);
        var predicate = await AssertSchemaRejectedAsync(predicateConnection);
        Assert.Contains(objectName, predicate.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(
        "AND PrincipalIdSha256 = @PrincipalIdSha256",
        "AND PrincipalIdSha256 = PrincipalIdSha256",
        "AND PrincipalIdSha256 = @PrincipalIdSha256")]
    [InlineData(
        "@ExistingRequestHash = @DecisionIdempotencyRequestHash",
        "@ExistingRequestHash = @ExistingRequestHash",
        "@ExistingRequestHash = @DecisionIdempotencyRequestHash")]
    [InlineData(
        "@LedgerCount = 0 AND",
        "@LedgerCount = 0 OR",
        "@LedgerCount = 0 AND")]
    [InlineData(
        "SELECT CAST(0 AS int) AS Disposition",
        "SELECT CAST(0 AS int)",
        "SELECT CAST(0 AS int) AS Disposition")]
    public async Task StartupValidator_RejectsDecisionProcedureBoundaryDrift(
        string requiredFragment,
        string replacement,
        string expectedMissingFragment)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "SubmitAgentJobDecision");
        var tampered = procedure.Replace(
            requiredFragment,
            replacement,
            StringComparison.Ordinal);
        Assert.NotEqual(procedure, tampered);
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "PROCEDURE:agent.SubmitAgentJobDecision definition is missing required fragment",
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains(expectedMissingFragment, exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsDecisionProcedureExecuteAsAndDynamicSql()
    {
        database.RequireAvailable();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "SubmitAgentJobDecision");

        var executeAsConnection = await CreateSchemaDatabaseAsync();
        var executeAs = procedure.Replace(
            "    @RejectingStatus tinyint\nAS",
            "    @RejectingStatus tinyint\nWITH EXECUTE AS OWNER\nAS",
            StringComparison.Ordinal);
        Assert.NotEqual(procedure, executeAs);
        await ExecuteAsync(executeAsConnection, executeAs);
        var executeAsException = await AssertSchemaRejectedAsync(executeAsConnection);
        Assert.Contains(
            "PROCEDURE:agent.SubmitAgentJobDecision must execute as CALLER",
            executeAsException.Message,
            StringComparison.Ordinal);

        var dynamicSqlConnection = await CreateSchemaDatabaseAsync();
        var end = procedure.LastIndexOf("\nEND;", StringComparison.Ordinal);
        Assert.True(end > 0);
        var dynamicSql = procedure.Insert(
            end,
            "\n    DECLARE @sql nvarchar(max) = N'SELECT 1';\n    EXEC(@sql);\n");
        await ExecuteAsync(dynamicSqlConnection, dynamicSql);
        var dynamicSqlException = await AssertSchemaRejectedAsync(dynamicSqlConnection);
        Assert.Contains(
            "PROCEDURE:agent.SubmitAgentJobDecision must not use dynamic SQL",
            dynamicSqlException.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredTablesAndColumns_IncludeImmutableDeveloperSessionResultContract()
    {
        var validatorType = GetValidatorType();
        var tablesField = validatorType.GetField(
            "RequiredTables",
            BindingFlags.NonPublic | BindingFlags.Static);
        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Scale: GetProperty<byte>(value, "Scale"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Identity: GetProperty<bool>(value, "Identity"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .Where(column => column.Table == "AgentDeveloperSessionResults")
            .ToArray();

        Assert.NotNull(tablesField);
        Assert.Contains(
            "AgentDeveloperSessionResults",
            Assert.IsType<string[]>(tablesField.GetValue(null)));
        Assert.Collection(
            columns,
            column => AssertColumn(column, "SessionId", "uniqueidentifier", 16, 0, false, null),
            column => AssertColumn(column, "SessionGeneration", "uniqueidentifier", 16, 0, false, null),
            column => AssertColumn(column, "SchemaVersion", "smallint", 2, 0, false, null),
            column => AssertColumn(column, "PatchPayload", "nvarchar", -1, 0, false, null),
            column => AssertColumn(column, "PatchHash", "char", 64, 0, false, "Latin1_General_100_BIN2"),
            column => AssertColumn(column, "LastLeaseOwner", "nvarchar", 400, 0, false, "Latin1_General_100_BIN2"),
            column => AssertColumn(column, "LastFencingToken", "bigint", 8, 0, false, null),
            column => AssertColumn(column, "CreatedAt", "datetimeoffset", 10, 7, false, null));
        Assert.All(columns, column => Assert.False(column.Identity));
    }

    [Fact]
    public void RequiredCancellationRequestReceiptContract_IsExactAndFailClosed()
    {
        var validatorType = GetValidatorType();
        var tablesField = validatorType.GetField(
            "RequiredTables",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(tablesField);
        Assert.Contains(
            "AgentJobCancellationRequests",
            Assert.IsType<string[]>(tablesField.GetValue(null)));

        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Where(value => GetProperty<string>(value, "Table") == "AgentJobCancellationRequests")
            .Select(value => (
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Scale: GetProperty<byte>(value, "Scale"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Identity: GetProperty<bool>(value, "Identity"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .ToArray();
        Assert.Equal(
            new (string Column, string Type, short MaxLength, byte Scale, bool Nullable, bool Identity, string? Collation)[]
            {
                ("JobId", "uniqueidentifier", 16, 0, false, false, null),
                ("RequestId", "uniqueidentifier", 16, 0, false, false, null),
                ("SchemaVersion", "smallint", 2, 0, false, false, null),
                ("FromStatus", "tinyint", 1, 0, false, false, null),
                ("ReasonCode", "nvarchar", 256, 0, false, false, "Latin1_General_100_BIN2"),
                ("Actor", "nvarchar", 512, 0, false, false, "Latin1_General_100_BIN2"),
                ("RequestedAt", "datetimeoffset", 10, 7, false, false, null),
                ("JobUpdatedAtBefore", "datetimeoffset", 10, 7, false, false, null),
                ("LeaseOwner", "nvarchar", 400, 0, true, false, "Latin1_General_100_BIN2"),
                ("FencingToken", "bigint", 8, 0, false, false, null),
                ("RequestFingerprintSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2")
            },
            columns);

        var indexes = GetStaticValues(validatorType, "RequiredIndexes")
            .Where(value => GetProperty<string>(value, "Table") == "AgentJobCancellationRequests")
            .Select(value => (
                Name: GetProperty<string>(value, "Name"),
                Unique: GetProperty<bool>(value, "Unique"),
                PrimaryKey: GetProperty<bool>(value, "PrimaryKey"),
                Type: GetProperty<byte>(value, "Type"),
                KeyColumns: GetProperty<string[]>(value, "KeyColumns")))
            .ToArray();
        Assert.Collection(
            indexes,
            index =>
            {
                Assert.Equal("PK_AgentJobCancellationRequests", index.Name);
                Assert.True(index.Unique);
                Assert.True(index.PrimaryKey);
                Assert.Equal((byte)1, index.Type);
                Assert.Equal(["JobId"], index.KeyColumns);
            },
            index =>
            {
                Assert.Equal("UQ_AgentJobCancellationRequests_RequestId", index.Name);
                Assert.True(index.Unique);
                Assert.False(index.PrimaryKey);
                Assert.Equal((byte)2, index.Type);
                Assert.Equal(["RequestId"], index.KeyColumns);
            });

        var checks = GetStaticValues(validatorType, "RequiredChecks")
            .Where(value => GetProperty<string>(value, "Table") == "AgentJobCancellationRequests")
            .ToDictionary(
                value => GetProperty<string>(value, "Name"),
                value => GetProperty<string>(value, "NormalizedDefinition"),
                StringComparer.Ordinal);
        Assert.Equal(5, checks.Count);
        Assert.Equal(
            NormalizePredicate("RequestId <> '00000000-0000-0000-0000-000000000000' AND SchemaVersion = 1 AND FromStatus IN (0, 1, 2)"),
            checks["CK_AgentJobCancellationRequests_Identity"]);
        Assert.Equal(
            NormalizePredicate("ReasonCode = N'job.cancellation-requested' AND Actor = N'system'"),
            checks["CK_AgentJobCancellationRequests_ReasonActor"]);
        Assert.Equal(
            NormalizePredicate("RequestedAt > JobUpdatedAtBefore"),
            checks["CK_AgentJobCancellationRequests_Timeline"]);
        Assert.Equal(
            NormalizePredicate("FencingToken >= 0 AND (FromStatus = 1 OR LeaseOwner IS NULL)"),
            checks["CK_AgentJobCancellationRequests_LeaseSnapshot"]);
        Assert.Equal(
            NormalizePredicate("LEN(RequestFingerprintSha256) = 64 AND RequestFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2"),
            checks["CK_AgentJobCancellationRequests_Fingerprint"]);

        var foreignKey = Assert.Single(
            GetStaticValues(validatorType, "RequiredForeignKeys"),
            value => GetProperty<string>(value, "Table") == "AgentJobCancellationRequests");
        Assert.Equal("FK_AgentJobCancellationRequests_AgentJobs", GetProperty<string>(foreignKey, "Name"));
        Assert.Equal(["JobId"], GetProperty<string[]>(foreignKey, "ParentColumns"));
        Assert.Equal("agent", GetProperty<string>(foreignKey, "ReferencedSchema"));
        Assert.Equal("AgentJobs", GetProperty<string>(foreignKey, "ReferencedTable"));
        Assert.Equal(["JobId"], GetProperty<string[]>(foreignKey, "ReferencedColumns"));
        Assert.Equal((byte)1, GetProperty<byte>(foreignKey, "DeleteAction"));
        Assert.Equal((byte)0, GetProperty<byte>(foreignKey, "UpdateAction"));

        var fragmentsField = validatorType.GetField(
            "RequiredProcedureDefinitionFragments",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(fragmentsField);
        var fragments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(fragmentsField.GetValue(null));
        var proceduresField = validatorType.GetField(
            "RequiredProcedures",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(proceduresField);
        Assert.Contains(
            "AssertAgentJobCancellationAcknowledgement",
            Assert.IsType<string[]>(proceduresField.GetValue(null)));

        var cancellationFragments = fragments["RequestAgentJobCancellation"];
        foreach (var fragment in new[]
                 {
                     "N'job.cancellation-requested'",
                     "@ExactCancelledFinalizationEventCount",
                     "N'$.result.status'",
                     "N'job.run-finalization-started'",
                     "N'job.run-finalization-recovery-scheduled'",
                     "INSERT agent.AgentJobCancellationRequests",
                     "HASHBYTES('SHA2_256'",
                     "AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)",
                     "@TenantIdSha256 char(64)",
                     "@PrincipalIdSha256 char(64)",
                     "job.TenantIdSha256 = @TenantIdSha256",
                     "job.PrincipalIdSha256 = @PrincipalIdSha256",
                     "@JobStatus IN (3, 4)",
                     "@JobStatus = 5 AND @JobCancellationRequested = 0",
                     "ORDER BY event.Sequence DESC",
                     "@TerminalEventCreatedAt < @TerminalCompletedAt",
                     "N'approval.rejected'",
                     "N'job.run-attempt-reconciled'",
                     "@JobStatus IN (6, 7)",
                     "N'$.result.approval.decisionOperationId'",
                     "DECLARE @ResultAccepted bit",
                     "DECLARE @ResultDisposition tinyint",
                     "DECLARE @ResultRequestId uniqueidentifier",
                     "DECLARE @ResultJobStatus tinyint",
                     "DECLARE @ResultJobUpdatedAt datetimeoffset(7)",
                     "@ResultAccepted AS Accepted",
                     "@ResultDisposition AS Disposition",
                     "@ResultRequestId AS RequestId",
                     "@ResultJobStatus AS JobStatus",
                     "@ResultJobUpdatedAt AS JobUpdatedAt",
                     "THROW 51274",
                     "THROW 51277",
                     "THROW 51278",
                     "THROW 51279"
                 })
        {
            Assert.Contains(fragment, cancellationFragments, StringComparer.Ordinal);
        }

        var acknowledgementFragments = fragments["AssertAgentJobCancellationAcknowledgement"];
        foreach (var fragment in new[]
                 {
                     "@@TRANCOUNT = 0",
                     "AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)",
                     "AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)",
                     "AgentJobEvents WITH (UPDLOCK, HOLDLOCK)",
                     "HASHBYTES('SHA2_256'",
                     "@CancellationRequestFromStatus <> 1",
                     "@TerminalEventCreatedAt < @CancellationRequestRequestedAt",
                     "SELECT CAST(0 AS bit) AS CanAcknowledge",
                     "SELECT CAST(1 AS bit) AS CanAcknowledge",
                     "THROW 51274",
                     "THROW 51275",
                     "THROW 51276"
                 })
        {
            Assert.Contains(fragment, acknowledgementFragments, StringComparer.Ordinal);
        }

        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var cancellationProcedure = ExtractProcedure(schema, "RequestAgentJobCancellation");
        Assert.Contains("@TenantIdSha256 char(64)", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("@PrincipalIdSha256 char(64)", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains(
            "job.TenantIdSha256 = @TenantIdSha256",
            cancellationProcedure,
            StringComparison.Ordinal);
        Assert.Contains(
            "job.PrincipalIdSha256 = @PrincipalIdSha256",
            cancellationProcedure,
            StringComparison.Ordinal);
        Assert.Contains("@ExactCancelledFinalizationEventCount", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("N'$.result.status'", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("N'job.run-finalization-started'", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("N'job.run-finalization-recovery-scheduled'", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("THROW 51274", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("THROW 51277", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("THROW 51278", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("THROW 51279", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("@JobStatus IN (6, 7)", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("N'$.result.approval.decisionOperationId'", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("@JobStatus IN (3, 4)", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("@TerminalEventCreatedAt < @TerminalCompletedAt", cancellationProcedure, StringComparison.Ordinal);
        Assert.Contains("HASHBYTES('SHA2_256'", cancellationProcedure, StringComparison.Ordinal);
        var acknowledgementProcedure = ExtractProcedure(schema, "AssertAgentJobCancellationAcknowledgement");
        Assert.Contains("@@TRANCOUNT = 0", acknowledgementProcedure, StringComparison.Ordinal);
        Assert.Contains("THROW 51274", acknowledgementProcedure, StringComparison.Ordinal);
        Assert.Contains("THROW 51275", acknowledgementProcedure, StringComparison.Ordinal);
        Assert.Contains("THROW 51276", acknowledgementProcedure, StringComparison.Ordinal);
        Assert.Contains("HASHBYTES('SHA2_256'", acknowledgementProcedure, StringComparison.Ordinal);
        Assert.Contains("THROW 51041", schema, StringComparison.Ordinal);
        Assert.Contains("THROW 51042", schema, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredOperatorCredentialRevocationLedgerContract_IsExactAndFailClosed()
    {
        var validatorType = GetValidatorType();
        var tablesField = validatorType.GetField(
            "RequiredTables",
            BindingFlags.NonPublic | BindingFlags.Static);
        var proceduresField = validatorType.GetField(
            "RequiredProcedures",
            BindingFlags.NonPublic | BindingFlags.Static);
        var fragmentsField = validatorType.GetField(
            "RequiredProcedureDefinitionFragments",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(tablesField);
        Assert.NotNull(proceduresField);
        Assert.NotNull(fragmentsField);
        Assert.Contains(
            "AgentCommandApprovalOperatorCredentialRevocations",
            Assert.IsType<string[]>(tablesField.GetValue(null)));
        var procedures = Assert.IsType<string[]>(proceduresField.GetValue(null));
        Assert.Contains("GetAgentCommandApprovalOperatorCredentialRevocations", procedures);
        Assert.Contains("RevokeAgentCommandApprovalOperatorCredential", procedures);

        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Where(value =>
                GetProperty<string>(value, "Table") ==
                "AgentCommandApprovalOperatorCredentialRevocations")
            .Select(value => (
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Scale: GetProperty<byte>(value, "Scale"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Identity: GetProperty<bool>(value, "Identity"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .ToArray();
        Assert.Equal(
            new (string Column, string Type, short MaxLength, byte Scale, bool Nullable, bool Identity, string? Collation)[]
            {
                ("RevocationSequence", "bigint", 8, 0, false, true, null),
                ("CredentialIdSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
                ("RevokedAtUtc", "datetime2", 8, 7, false, false, null),
                ("ReasonCode", "varchar", 128, 0, false, false, "Latin1_General_100_BIN2"),
                ("RevokedByActorSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2")
            },
            columns);

        var indexes = GetStaticValues(validatorType, "RequiredIndexes")
            .Where(value =>
                GetProperty<string>(value, "Table") ==
                "AgentCommandApprovalOperatorCredentialRevocations")
            .Select(value => (
                Name: GetProperty<string>(value, "Name"),
                Unique: GetProperty<bool>(value, "Unique"),
                PrimaryKey: GetProperty<bool>(value, "PrimaryKey"),
                Type: GetProperty<byte>(value, "Type"),
                KeyColumns: GetProperty<string[]>(value, "KeyColumns"),
                IncludedColumns: GetProperty<string[]>(value, "IncludedColumns")))
            .ToArray();
        Assert.Equal(2, indexes.Length);
        Assert.Equal("PK_AgentCommandApprovalOperatorCredentialRevocations", indexes[0].Name);
        Assert.True(indexes[0].Unique);
        Assert.True(indexes[0].PrimaryKey);
        Assert.Equal((byte)1, indexes[0].Type);
        Assert.Equal(["RevocationSequence"], indexes[0].KeyColumns);
        Assert.Empty(indexes[0].IncludedColumns);
        Assert.Equal(
            "UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256",
            indexes[1].Name);
        Assert.True(indexes[1].Unique);
        Assert.False(indexes[1].PrimaryKey);
        Assert.Equal((byte)2, indexes[1].Type);
        Assert.Equal(["CredentialIdSha256"], indexes[1].KeyColumns);
        Assert.Empty(indexes[1].IncludedColumns);

        var checks = GetStaticValues(validatorType, "RequiredChecks")
            .Where(value =>
                GetProperty<string>(value, "Table") ==
                "AgentCommandApprovalOperatorCredentialRevocations")
            .ToDictionary(
                value => GetProperty<string>(value, "Name"),
                value => GetProperty<string>(value, "NormalizedDefinition"),
                StringComparer.Ordinal);
        Assert.Equal(3, checks.Count);
        Assert.Equal(
            NormalizePredicate("""
                DATALENGTH(CredentialIdSha256) = 64
                AND CredentialIdSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                """),
            checks["CK_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256"]);
        Assert.Equal(
            NormalizePredicate("""
                DATALENGTH(ReasonCode) BETWEEN 1 AND 128
                AND ReasonCode = LTRIM(RTRIM(ReasonCode))
                AND ReasonCode NOT LIKE '%[^a-z0-9._-]%' COLLATE Latin1_General_100_BIN2
                """),
            checks["CK_AgentCommandApprovalOperatorCredentialRevocations_ReasonCode"]);
        Assert.Equal(
            NormalizePredicate("""
                DATALENGTH(RevokedByActorSha256) = 64
                AND RevokedByActorSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                """),
            checks["CK_AgentCommandApprovalOperatorCredentialRevocations_RevokedByActorSha256"]);

        var defaultConstraint = Assert.Single(
            GetStaticValues(validatorType, "RequiredDefaults"),
            value =>
                GetProperty<string>(value, "Table") ==
                "AgentCommandApprovalOperatorCredentialRevocations");
        Assert.Equal(
            "DF_AgentCommandApprovalOperatorCredentialRevocations_RevokedAtUtc",
            GetProperty<string>(defaultConstraint, "Name"));
        Assert.Equal("RevokedAtUtc", GetProperty<string>(defaultConstraint, "Column"));
        Assert.Equal(NormalizePredicate("SYSUTCDATETIME()"), GetProperty<string>(defaultConstraint, "NormalizedDefinition"));

        var fragments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(
            fragmentsField.GetValue(null));
        Assert.Equal(
            [
                "@CredentialIdsJson nvarchar(max)",
                "ISJSON(@CredentialIdsJson)",
                "OPENJSON(@CredentialIdsJson)",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "WITH (HOLDLOCK)",
                "RequestedCredentialCount",
                "RevokedCredentialCount",
                "HighWatermark",
                "TODATETIMEOFFSET",
                "ORDER BY revocation.RevocationSequence"
            ],
            fragments["GetAgentCommandApprovalOperatorCredentialRevocations"]);
        Assert.Equal(
            [
                "@CredentialIdSha256 varchar(128)",
                "@ReasonCode varchar(128)",
                "@RevokedByActorSha256 varchar(128)",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "WITH (UPDLOCK, HOLDLOCK)",
                "INSERT agent.AgentCommandApprovalOperatorCredentialRevocations",
                "(CredentialIdSha256, ReasonCode, RevokedByActorSha256)",
                "SCOPE_IDENTITY",
                "SELECT @RevokedAtUtc = RevokedAtUtc",
                "TODATETIMEOFFSET(@RevokedAtUtc, '+00:00') AS RevokedAtUtc",
                "AlreadyRevoked",
                "THROW 51302"
            ],
            fragments["RevokeAgentCommandApprovalOperatorCredential"]);
    }

    [Fact]
    public void RequiredCommandApprovalColumns_BindExactExecutionScope()
    {
        var validatorType = GetValidatorType();
        var tablesField = validatorType.GetField(
            "RequiredTables",
            BindingFlags.NonPublic | BindingFlags.Static);
        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Scale: GetProperty<byte>(value, "Scale"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Identity: GetProperty<bool>(value, "Identity"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .Where(column => column.Table == "AgentCommandApprovalRequests")
            .Select(column => (
                column.Column,
                column.Type,
                column.MaxLength,
                column.Scale,
                column.Nullable,
                column.Identity,
                column.Collation))
            .ToArray();

        Assert.NotNull(tablesField);
        Assert.Contains(
            "AgentCommandApprovalRequests",
            Assert.IsType<string[]>(tablesField.GetValue(null)));

        var expected = new (string Column, string Type, short MaxLength, byte Scale, bool Nullable, bool Identity, string? Collation)[]
        {
            ("ApprovalId", "uniqueidentifier", 16, 0, false, false, null),
            ("JobId", "uniqueidentifier", 16, 0, false, false, null),
            ("RunId", "uniqueidentifier", 16, 0, false, false, null),
            ("RunAttemptId", "uniqueidentifier", 16, 0, false, false, null),
            ("OperationId", "uniqueidentifier", 16, 0, false, false, null),
            ("NodeExecutionId", "uniqueidentifier", 16, 0, false, false, null),
            ("Status", "tinyint", 1, 0, false, false, null),
            ("ProjectScopeSchemaVersion", "smallint", 2, 0, false, false, null),
            ("ProjectScopeSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("RequestSchemaVersion", "smallint", 2, 0, false, false, null),
            ("CommandFingerprintSchemaVersion", "smallint", 2, 0, false, false, null),
            ("CommandFingerprintSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("WorkspaceFingerprintSchemaVersion", "smallint", 2, 0, false, false, null),
            ("WorkspaceFingerprintSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("HardPolicySchemaVersion", "smallint", 2, 0, false, false, null),
            ("HardPolicySha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("AuthorizationPolicySchemaVersion", "smallint", 2, 0, false, false, null),
            ("AuthorizationPolicySha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("ExecutionEnvironmentSchemaVersion", "smallint", 2, 0, false, false, null),
            ("ExecutionEnvironmentSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("TargetEnvironmentSchemaVersion", "smallint", 2, 0, false, false, null),
            ("TargetEnvironmentSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("ToolArtifactSchemaVersion", "smallint", 2, 0, false, false, null),
            ("ToolArtifactSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("OperationInputHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
            ("RequestReasonCode", "nvarchar", 256, 0, false, false, "Latin1_General_100_BIN2"),
            ("RequestedAt", "datetimeoffset", 10, 7, false, false, null),
            ("ExpiresAt", "datetimeoffset", 10, 7, false, false, null),
            ("DecisionAt", "datetimeoffset", 10, 7, true, false, null),
            ("DecisionActor", "nvarchar", 512, 0, true, false, "Latin1_General_100_BIN2"),
            ("DecisionReasonCode", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
            ("DecisionTicketHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
            ("DecisionIdempotencyKeyHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
            ("DecisionAuthorizationSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
            ("ConsumedAt", "datetimeoffset", 10, 7, true, false, null),
            ("ConsumedLeaseOwner", "nvarchar", 400, 0, true, false, "Latin1_General_100_BIN2"),
            ("ConsumedFencingToken", "bigint", 8, 0, true, false, null),
            ("ConsumedDispatchCount", "int", 4, 0, true, false, null),
            ("UpdatedAt", "datetimeoffset", 10, 7, false, false, null)
        };

        Assert.Equal(expected, columns);
    }

    [Fact]
    public void RequiredCommandApprovalIndexes_EnforceOneRequestPerOperation()
    {
        var indexes = GetStaticValues(GetValidatorType(), "RequiredIndexes")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Name: GetProperty<string>(value, "Name"),
                Unique: GetProperty<bool>(value, "Unique"),
                PrimaryKey: GetProperty<bool>(value, "PrimaryKey"),
                Type: GetProperty<byte>(value, "Type"),
                KeyColumns: GetProperty<string[]>(value, "KeyColumns"),
                IncludedColumns: GetProperty<string[]>(value, "IncludedColumns")))
            .Where(index => index.Table == "AgentCommandApprovalRequests")
            .ToArray();

        Assert.Collection(
            indexes,
            index =>
            {
                Assert.Equal("PK_AgentCommandApprovalRequests", index.Name);
                Assert.True(index.Unique);
                Assert.True(index.PrimaryKey);
                Assert.Equal(1, index.Type);
                Assert.Equal(["ApprovalId"], index.KeyColumns);
                Assert.Empty(index.IncludedColumns);
            },
            index =>
            {
                Assert.Equal("UQ_AgentCommandApprovalRequests_Operation", index.Name);
                Assert.True(index.Unique);
                Assert.False(index.PrimaryKey);
                Assert.Equal(2, index.Type);
                Assert.Equal(["OperationId"], index.KeyColumns);
                Assert.Empty(index.IncludedColumns);
            },
            index =>
            {
                Assert.Equal("UQ_AgentCommandApprovalRequests_EventScope", index.Name);
                Assert.True(index.Unique);
                Assert.False(index.PrimaryKey);
                Assert.Equal(2, index.Type);
                Assert.Equal(
                    ["ApprovalId", "JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId"],
                    index.KeyColumns);
                Assert.Empty(index.IncludedColumns);
            },
            index =>
            {
                Assert.Equal("IX_AgentCommandApprovalRequests_JobStatus", index.Name);
                Assert.False(index.Unique);
                Assert.False(index.PrimaryKey);
                Assert.Equal(["JobId", "Status", "RequestedAt"], index.KeyColumns);
                Assert.Equal(["RunAttemptId", "OperationId", "ExpiresAt"], index.IncludedColumns);
            },
            index =>
            {
                Assert.Equal("IX_AgentCommandApprovalRequests_StatusExpiry", index.Name);
                Assert.False(index.Unique);
                Assert.False(index.PrimaryKey);
                Assert.Equal(["Status", "ExpiresAt", "RequestedAt"], index.KeyColumns);
                Assert.Equal(["JobId", "OperationId"], index.IncludedColumns);
            },
            index =>
            {
                Assert.Equal("IX_AgentCommandApprovalRequests_OperatorPending", index.Name);
                Assert.False(index.Unique);
                Assert.False(index.PrimaryKey);
                Assert.Equal(["ProjectScopeSha256", "Status", "RequestedAt", "ApprovalId"], index.KeyColumns);
                Assert.Equal(
                    ["JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId", "RequestReasonCode", "ExpiresAt", "UpdatedAt"],
                    index.IncludedColumns);
            },
            index =>
            {
                Assert.Equal("IX_AgentCommandApprovalRequests_ExpiryReaper", index.Name);
                Assert.False(index.Unique);
                Assert.False(index.PrimaryKey);
                Assert.Equal(["Status", "ExpiresAt", "ApprovalId"], index.KeyColumns);
                Assert.Equal(
                    ["JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId", "UpdatedAt"],
                    index.IncludedColumns);
            });
    }

    [Fact]
    public void RequiredCommandApprovalExecutionChainIndexes_FreezeParentOwnershipTuples()
    {
        var indexes = GetStaticValues(GetValidatorType(), "RequiredIndexes")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Name: GetProperty<string>(value, "Name"),
                Unique: GetProperty<bool>(value, "Unique"),
                KeyColumns: GetProperty<string[]>(value, "KeyColumns")))
            .ToArray();

        Assert.Contains(indexes, index =>
            index.Table == "AgentRunAttempts" &&
            index.Name == "UQ_AgentRunAttempts_ExecutionChain" &&
            index.Unique &&
            index.KeyColumns.SequenceEqual(["RunAttemptId", "JobId", "RunId"]));
        Assert.Contains(indexes, index =>
            index.Table == "AgentNodeExecutions" &&
            index.Name == "UQ_AgentNodeExecutions_ExecutionChain" &&
            index.Unique &&
            index.KeyColumns.SequenceEqual(["NodeExecutionId", "RunAttemptId"]));
        Assert.Contains(indexes, index =>
            index.Table == "AgentActionOperations" &&
            index.Name == "UQ_AgentActionOperations_ExecutionChain" &&
            index.Unique &&
            index.KeyColumns.SequenceEqual(["OperationId", "NodeExecutionId"]));
    }

    [Fact]
    public void RequiredCommandApprovalChecks_EnforceFailClosedLifecycle()
    {
        var checks = GetStaticValues(GetValidatorType(), "RequiredChecks")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Name: GetProperty<string>(value, "Name"),
                Definition: GetProperty<string>(value, "NormalizedDefinition")))
            .Where(check => check.Table == "AgentCommandApprovalRequests")
            .ToArray();

        Assert.Equal(
            [
                "CK_AgentCommandApprovalRequests_Status",
                "CK_AgentCommandApprovalRequests_SchemaVersions",
                "CK_AgentCommandApprovalRequests_HashFormats",
                "CK_AgentCommandApprovalRequests_OperatorScope",
                "CK_AgentCommandApprovalRequests_ReasonCodes",
                "CK_AgentCommandApprovalRequests_RequestWindow",
                "CK_AgentCommandApprovalRequests_Lifecycle"
            ],
            checks.Select(check => check.Name));

        Assert.Equal("status>=0andstatus<=5", checks[0].Definition);
        Assert.Contains("projectscopeschemaversion=1", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("requestschemaversion=1", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("authorizationpolicyschemaversion>0", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("commandfingerprintsha256notlike'%[^0-9a-f]%'collatelatin1_general_100_bin2", checks[2].Definition, StringComparison.Ordinal);
        Assert.Contains("decisionidempotencykeyhashisnullor", checks[2].Definition, StringComparison.Ordinal);
        Assert.Contains("projectscopeschemaversion=1", checks[3].Definition, StringComparison.Ordinal);
        Assert.Contains(
            "projectscopesha256notlike'%[^0-9a-f]%'collatelatin1_general_100_bin2",
            checks[3].Definition,
            StringComparison.Ordinal);
        Assert.Contains("decisionauthorizationsha256isnullor", checks[3].Definition, StringComparison.Ordinal);
        Assert.Contains("lenrequestreasoncode>0", checks[4].Definition, StringComparison.Ordinal);
        Assert.Contains(
            "requestreasoncodenotlike'%[^-a-z0-9._:]%'collatelatin1_general_100_bin2",
            checks[4].Definition,
            StringComparison.Ordinal);
        Assert.Contains(
            "decisionreasoncodenotlike'%[^-a-z0-9._:]%'collatelatin1_general_100_bin2",
            checks[4].Definition,
            StringComparison.Ordinal);
        Assert.Contains("requestedat<expiresat", checks[5].Definition, StringComparison.Ordinal);

        var lifecycle = checks[6].Definition;
        Assert.Contains("status=0", lifecycle, StringComparison.Ordinal);
        Assert.Contains("status=1", lifecycle, StringComparison.Ordinal);
        Assert.Contains("status=2", lifecycle, StringComparison.Ordinal);
        Assert.Contains("decisionidempotencykeyhashisnotnull", lifecycle, StringComparison.Ordinal);
        Assert.Contains("decisionauthorizationsha256isnotnull", lifecycle, StringComparison.Ordinal);
        Assert.Contains("decisionauthorizationsha256isnull", lifecycle, StringComparison.Ordinal);
        Assert.Contains("status=3", lifecycle, StringComparison.Ordinal);
        Assert.Contains("decisionactorisnotnullanddecisionactor=n'system'", lifecycle, StringComparison.Ordinal);
        Assert.Contains(
            "decisionreasoncodeisnotnullanddecisionreasoncode=n'approval.expired'",
            lifecycle,
            StringComparison.Ordinal);
        Assert.Contains("status=4", lifecycle, StringComparison.Ordinal);
        Assert.Contains(
            "consumedfencingtokenisnotnullandconsumedfencingtoken>0",
            lifecycle,
            StringComparison.Ordinal);
        Assert.Contains(
            "consumeddispatchcountisnotnullandconsumeddispatchcount=1",
            lifecycle,
            StringComparison.Ordinal);
        Assert.Contains("consumedat<=expiresat", lifecycle, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredCommandApprovalForeignKeys_BindJobAttemptAndOperation()
    {
        var foreignKeys = GetStaticValues(GetValidatorType(), "RequiredForeignKeys")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Name: GetProperty<string>(value, "Name"),
                ParentColumns: GetProperty<string[]>(value, "ParentColumns"),
                ReferencedSchema: GetProperty<string>(value, "ReferencedSchema"),
                ReferencedTable: GetProperty<string>(value, "ReferencedTable"),
                ReferencedColumns: GetProperty<string[]>(value, "ReferencedColumns")))
            .Where(foreignKey => foreignKey.Table == "AgentCommandApprovalRequests")
            .ToArray();

        Assert.Collection(
            foreignKeys,
            foreignKey => AssertApprovalForeignKey(
                foreignKey,
                "FK_AgentCommandApprovalRequests_Job",
                "JobId",
                "AgentJobs",
                "JobId"),
            foreignKey => AssertApprovalForeignKey(
                foreignKey,
                "FK_AgentCommandApprovalRequests_RunAttempt",
                "RunAttemptId",
                "AgentRunAttempts",
                "RunAttemptId"),
            foreignKey => AssertApprovalForeignKey(
                foreignKey,
                "FK_AgentCommandApprovalRequests_Operation",
                "OperationId",
                "AgentActionOperations",
                "OperationId"),
            foreignKey => AssertApprovalCompositeForeignKey(
                foreignKey,
                "FK_AgentCommandApprovalRequests_RunScope",
                ["RunAttemptId", "JobId", "RunId"],
                "AgentRunAttempts",
                ["RunAttemptId", "JobId", "RunId"]),
            foreignKey => AssertApprovalCompositeForeignKey(
                foreignKey,
                "FK_AgentCommandApprovalRequests_NodeScope",
                ["NodeExecutionId", "RunAttemptId"],
                "AgentNodeExecutions",
                ["NodeExecutionId", "RunAttemptId"]),
            foreignKey => AssertApprovalCompositeForeignKey(
                foreignKey,
                "FK_AgentCommandApprovalRequests_OperationScope",
                ["OperationId", "NodeExecutionId"],
                "AgentActionOperations",
                ["OperationId", "NodeExecutionId"]));
    }


    [Fact]
    public void RequiredCommandApprovalEventColumns_FreezeDispatchConsumableContract()
    {
        var validatorType = GetValidatorType();
        var tablesField = validatorType.GetField(
            "RequiredTables",
            BindingFlags.NonPublic | BindingFlags.Static);
        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Select(value => (
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Scale: GetProperty<byte>(value, "Scale"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Identity: GetProperty<bool>(value, "Identity"),
                Collation: GetNullableStringProperty(value, "Collation"),
                Table: GetProperty<string>(value, "Table")))
            .Where(column => column.Table == "AgentCommandApprovalEvents")
            .Select(column => (
                column.Column,
                column.Type,
                column.MaxLength,
                column.Scale,
                column.Nullable,
                column.Identity,
                column.Collation))
            .ToArray();

        Assert.NotNull(tablesField);
        Assert.Contains(
            "AgentCommandApprovalEvents",
            Assert.IsType<string[]>(tablesField.GetValue(null)));
        Assert.Equal(
            new (string Column, string Type, short MaxLength, byte Scale, bool Nullable, bool Identity, string? Collation)[]
            {
                ("ApprovalEventId", "bigint", 8, 0, false, true, null),
                ("ApprovalId", "uniqueidentifier", 16, 0, false, false, null),
                ("ApprovalSequence", "int", 4, 0, false, false, null),
                ("JobId", "uniqueidentifier", 16, 0, false, false, null),
                ("RunId", "uniqueidentifier", 16, 0, false, false, null),
                ("RunAttemptId", "uniqueidentifier", 16, 0, false, false, null),
                ("NodeExecutionId", "uniqueidentifier", 16, 0, false, false, null),
                ("OperationId", "uniqueidentifier", 16, 0, false, false, null),
                ("EventType", "nvarchar", 128, 0, false, false, "Latin1_General_100_BIN2"),
                ("FromStatus", "tinyint", 1, 0, true, false, null),
                ("ToStatus", "tinyint", 1, 0, false, false, null),
                ("ReasonCode", "nvarchar", 256, 0, false, false, "Latin1_General_100_BIN2"),
                ("Actor", "nvarchar", 512, 0, true, false, "Latin1_General_100_BIN2"),
                ("DecisionTicketHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
                ("DecisionIdempotencyKeyHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
                ("LeaseOwner", "nvarchar", 400, 0, true, false, "Latin1_General_100_BIN2"),
                ("FencingToken", "bigint", 8, 0, true, false, null),
                ("WorkerVersion", "nvarchar", 128, 0, true, false, "Latin1_General_100_BIN2"),
                ("CreatedAt", "datetimeoffset", 10, 7, false, false, null)
            },
            columns);
    }

    [Fact]
    public void RequiredCommandApprovalEventIndexesAndChecks_FreezeConsumedTransition()
    {
        var indexes = GetStaticValues(GetValidatorType(), "RequiredIndexes")
            .Where(value => GetProperty<string>(value, "Table") == "AgentCommandApprovalEvents")
            .Select(value => (
                Name: GetProperty<string>(value, "Name"),
                Unique: GetProperty<bool>(value, "Unique"),
                PrimaryKey: GetProperty<bool>(value, "PrimaryKey"),
                Type: GetProperty<byte>(value, "Type"),
                KeyColumns: GetProperty<string[]>(value, "KeyColumns"),
                IncludedColumns: GetProperty<string[]>(value, "IncludedColumns")))
            .ToArray();
        Assert.Collection(
            indexes,
            index =>
            {
                Assert.Equal("PK_AgentCommandApprovalEvents", index.Name);
                Assert.True(index.Unique);
                Assert.True(index.PrimaryKey);
                Assert.Equal(1, index.Type);
                Assert.Equal(["ApprovalEventId"], index.KeyColumns);
            },
            index =>
            {
                Assert.Equal("UQ_AgentCommandApprovalEvents_ApprovalSequence", index.Name);
                Assert.True(index.Unique);
                Assert.False(index.PrimaryKey);
                Assert.Equal(["ApprovalId", "ApprovalSequence"], index.KeyColumns);
            },
            index =>
            {
                Assert.Equal("IX_AgentCommandApprovalEvents_OperationTime", index.Name);
                Assert.False(index.Unique);
                Assert.Equal(["OperationId", "CreatedAt"], index.KeyColumns);
                Assert.Equal(
                    ["ApprovalId", "ApprovalSequence", "EventType", "ToStatus", "ReasonCode"],
                    index.IncludedColumns);
            });

        var checks = GetStaticValues(GetValidatorType(), "RequiredChecks")
            .Where(value => GetProperty<string>(value, "Table") == "AgentCommandApprovalEvents")
            .Select(value => (
                Name: GetProperty<string>(value, "Name"),
                Definition: GetProperty<string>(value, "NormalizedDefinition")))
            .ToArray();
        Assert.Equal(
            [
                "CK_AgentCommandApprovalEvents_Sequence",
                "CK_AgentCommandApprovalEvents_Lifecycle",
                "CK_AgentCommandApprovalEvents_ReasonCode",
                "CK_AgentCommandApprovalEvents_Digests"
            ],
            checks.Select(check => check.Name));
        Assert.Contains("eventtype=n'Created'andapprovalsequence=1", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("eventtype=n'Granted'andapprovalsequence=2", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("eventtype=n'Denied'andapprovalsequence=2", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("eventtype=n'Expired'andapprovalsequence=2", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("eventtype=n'Cancelled'andapprovalsequence=2", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("fromstatusisnotnullandfromstatus=0andtostatus=5", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("reasoncode=n'approval.job-cancelled'", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("eventtype=n'Consumed'andapprovalsequence=3", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("fromstatusisnotnullandfromstatus=1andtostatus=4", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("reasoncode=n'approval.consumed'", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("leaseownerisnotnullandlenleaseowner>0", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("fencingtokenisnotnullandfencingtoken>0", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains("workerversionisnotnullandlenworkerversion>0", checks[1].Definition, StringComparison.Ordinal);
        Assert.Contains(
            "reasoncodenotlike'%[^-a-z0-9._:]%'collatelatin1_general_100_bin2",
            checks[2].Definition,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredCommandApprovalEventForeignKey_BindsFullExecutionChain()
    {
        var foreignKey = Assert.Single(
            GetStaticValues(GetValidatorType(), "RequiredForeignKeys"),
            value => GetProperty<string>(value, "Table") == "AgentCommandApprovalEvents");

        Assert.Equal("FK_AgentCommandApprovalEvents_RequestScope", GetProperty<string>(foreignKey, "Name"));
        Assert.Equal(
            ["ApprovalId", "JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId"],
            GetProperty<string[]>(foreignKey, "ParentColumns"));
        Assert.Equal("agent", GetProperty<string>(foreignKey, "ReferencedSchema"));
        Assert.Equal("AgentCommandApprovalRequests", GetProperty<string>(foreignKey, "ReferencedTable"));
        Assert.Equal(
            ["ApprovalId", "JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId"],
            GetProperty<string[]>(foreignKey, "ReferencedColumns"));
    }

    [Fact]
    public void CommandApprovalProcedureSql_UsesFinalEventShapeWideDigestInputsAndLeastPrivilege()
    {
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());

        Assert.Contains("ApprovalEventId bigint IDENTITY(1,1) NOT NULL", schema, StringComparison.Ordinal);
        Assert.Contains("ApprovalId, ApprovalSequence, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId", schema, StringComparison.Ordinal);
        Assert.Contains("EventType, FromStatus, ToStatus, ReasonCode, Actor", schema, StringComparison.Ordinal);
        Assert.Contains("DecisionTicketHash, DecisionIdempotencyKeyHash", schema, StringComparison.Ordinal);
        Assert.Contains("LeaseOwner, FencingToken, WorkerVersion, CreatedAt", schema, StringComparison.Ordinal);
        Assert.Contains("N'Consumed', @ExpectedStatus, 4, N'approval.consumed'", schema, StringComparison.Ordinal);
        Assert.Contains("IF @@TRANCOUNT = 0", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN TRANSACTION;", ExtractProcedure(schema, "ConsumeAgentCommandApprovalForDispatch"), StringComparison.Ordinal);
        Assert.DoesNotContain("COMMIT TRANSACTION;", ExtractProcedure(schema, "ConsumeAgentCommandApprovalForDispatch"), StringComparison.Ordinal);
        var consume = ExtractProcedure(schema, "ConsumeAgentCommandApprovalForDispatch");
        Assert.DoesNotContain("operation.WorkerVersion = @WorkerVersion", consume, StringComparison.Ordinal);
        Assert.Contains("IF @Now >= @CurrentExpiresAt", consume, StringComparison.Ordinal);
        Assert.Contains("AND ExpiresAt > @Now", consume, StringComparison.Ordinal);

        var create = ExtractProcedure(schema, "CreateAgentCommandApprovalRequest");
        var decide = ExtractProcedure(schema, "DecideAgentCommandApprovalRequest");
        var decideAndRequeue = ExtractProcedure(schema, "DecideAgentCommandApprovalAndRequeueJob");
        foreach (var parameter in new[]
        {
            "@CommandFingerprintSha256", "@WorkspaceFingerprintSha256", "@HardPolicySha256",
            "@AuthorizationPolicySha256", "@ExecutionEnvironmentSha256", "@TargetEnvironmentSha256",
            "@ToolArtifactSha256", "@OperationInputHash", "@ActorSha256",
            "@IdempotencyKeySha256", "@TicketSha256"
        })
        {
            Assert.Contains($"{parameter} varchar(128)", create, StringComparison.Ordinal);
            Assert.Contains($"DATALENGTH({parameter})", create, StringComparison.Ordinal);
        }
        Assert.Contains("@ActorSha256 varchar(128)", decide, StringComparison.Ordinal);
        Assert.Contains("@IdempotencyKeySha256 varchar(128)", decide, StringComparison.Ordinal);
        Assert.Contains("@TicketSha256 varchar(128)", decide, StringComparison.Ordinal);
        Assert.Contains("DATALENGTH(@DecisionReasonCode) > 256", decide, StringComparison.Ordinal);
        Assert.Contains("WITH (UPDLOCK, HOLDLOCK)", create, StringComparison.Ordinal);
        Assert.Contains("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", create, StringComparison.Ordinal);
        Assert.Contains("SYSUTCDATETIME()", decide, StringComparison.Ordinal);
        Assert.Contains("@@ROWCOUNT <> 1", decide, StringComparison.Ordinal);
        Assert.Contains("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("EXEC agent.DecideAgentCommandApprovalRequest", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("INSERT agent.AgentJobEvents", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("UPDATE agent.AgentJobs", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("JSON_VALUE(@JobPayload, N'$.lastEventSequence')", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("THROW 51216", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("THROW 51217", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("THROW 51218", decideAndRequeue, StringComparison.Ordinal);
        Assert.DoesNotContain("EXECUTE AS", decideAndRequeue, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sp_executesql", decideAndRequeue, StringComparison.OrdinalIgnoreCase);

        var suspend = ExtractProcedure(schema, "SuspendAgentJobForCommandApproval");
        var listForOperator = ExtractProcedure(schema, "ListPendingAgentCommandApprovalsForOperator");
        var getForOperator = ExtractProcedure(schema, "GetAgentCommandApprovalForOperator");
        Assert.Contains("@ProjectScopeSchemaVersion smallint", create, StringComparison.Ordinal);
        Assert.Contains("@ProjectScopeSha256 varchar(128)", create, StringComparison.Ordinal);
        Assert.Contains("ProjectScopeSchemaVersion, ProjectScopeSha256", create, StringComparison.Ordinal);
        Assert.Contains("approval.ProjectScopeSha256 = @ProjectScopeSha256", suspend, StringComparison.Ordinal);
        Assert.Contains("@DecisionAuthorizationSha256 varchar(128)", decide, StringComparison.Ordinal);
        Assert.Contains("DecisionAuthorizationSha256 = @DecisionAuthorizationSha256", decide, StringComparison.Ordinal);
        Assert.Contains("@AuthorizationContractVersion smallint", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("@AuthorizationRole tinyint", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("@AuthorizationRole NOT IN (1, 2, 3)", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("@DecisionStatus = 1 AND @AuthorizationRole <> 3", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("@DecisionStatus = 2 AND @AuthorizationRole NOT IN (2, 3)", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("command-approval-operator-authorization/v1", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("CHAR(0) + @ProjectScopeSha256", decideAndRequeue, StringComparison.Ordinal);
        Assert.Contains("approval.ProjectScopeSha256 = @ProjectScopeSha256", listForOperator, StringComparison.Ordinal);
        Assert.Contains("approval.ProjectScopeSha256 = @ProjectScopeSha256", getForOperator, StringComparison.Ordinal);

        var fragmentsField = GetValidatorType().GetField(
            "RequiredProcedureDefinitionFragments",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(fragmentsField);
        var requiredFragments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(
            fragmentsField.GetValue(null));
        var suspensionResponseFragments = requiredFragments["SuspendAgentJobForCommandApproval"];
        foreach (var fragment in new[]
                 {
                     "@ApprovalId uniqueidentifier",
                     "@OperationId uniqueidentifier",
                     "DECLARE @RequestedAt datetimeoffset(7)",
                     "DECLARE @ExpiresAt datetimeoffset(7)",
                     "DECLARE @IdempotentReplay bit",
                     "@ApprovalId AS ApprovalId",
                     "@OperationId AS OperationId",
                     "@RequestedAt AS RequestedAt",
                     "@ExpiresAt AS ExpiresAt",
                     "@IdempotentReplay AS IdempotentReplay"
                 })
        {
            Assert.Contains(fragment, suspensionResponseFragments, StringComparer.Ordinal);
        }

        foreach (var procedureName in new[]
                 {
                     "CreateAgentCommandApprovalRequest",
                     "SuspendAgentJobForCommandApproval",
                     "DecideAgentCommandApprovalRequest",
                     "DecideAgentCommandApprovalAndRequeueJob",
                     "ListPendingAgentCommandApprovalsForOperator",
                     "GetAgentCommandApprovalForOperator"
                 })
        {
            var procedure = ExtractProcedure(schema, procedureName);
            foreach (var fragment in requiredFragments[procedureName])
                Assert.Contains(fragment, procedure, StringComparison.OrdinalIgnoreCase);
        }

        var load = ExtractProcedure(schema, "LoadAgentCommandApprovalForDispatch");
        var assertNoApproval = ExtractProcedure(schema, "AssertNoAgentCommandApprovalForDispatch");
        Assert.Contains("IF @@TRANCOUNT = 0", load, StringComparison.Ordinal);
        Assert.Contains("WITH (UPDLOCK, HOLDLOCK)", load, StringComparison.Ordinal);
        Assert.Contains("UQ_AgentCommandApprovalRequests_Operation", load, StringComparison.Ordinal);
        Assert.Contains("IF @@TRANCOUNT = 0", assertNoApproval, StringComparison.Ordinal);
        Assert.Contains("IF EXISTS", assertNoApproval, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN TRANSACTION;", load, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN TRANSACTION;", assertNoApproval, StringComparison.Ordinal);

        Assert.Contains("GRANT EXECUTE ON OBJECT::agent.LoadAgentCommandApprovalForDispatch TO coding_agent_runtime", schema, StringComparison.Ordinal);
        Assert.Contains("GRANT EXECUTE ON OBJECT::agent.AssertNoAgentCommandApprovalForDispatch TO coding_agent_runtime", schema, StringComparison.Ordinal);
        Assert.Contains("GRANT EXECUTE ON OBJECT::agent.ConsumeAgentCommandApprovalForDispatch TO coding_agent_runtime", schema, StringComparison.Ordinal);
        Assert.Contains("DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalRequest TO coding_agent_runtime", schema, StringComparison.Ordinal);
        Assert.Contains("DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalAndRequeueJob TO coding_agent_runtime", schema, StringComparison.Ordinal);
        Assert.Contains("GRANT EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalAndRequeueJob TO coding_agent_command_approval_operator", schema, StringComparison.Ordinal);
        Assert.Contains("DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalRequest TO coding_agent_command_approval_operator", schema, StringComparison.Ordinal);
        Assert.Contains("DENY EXECUTE ON OBJECT::agent.LoadAgentCommandApprovalForDispatch TO coding_agent_command_approval_operator", schema, StringComparison.Ordinal);
        Assert.Contains("DENY EXECUTE ON OBJECT::agent.AssertNoAgentCommandApprovalForDispatch TO coding_agent_command_approval_operator", schema, StringComparison.Ordinal);
        Assert.Contains("DENY EXECUTE ON OBJECT::agent.ConsumeAgentCommandApprovalForDispatch TO coding_agent_command_approval_operator", schema, StringComparison.Ordinal);
        Assert.Contains("DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP", schema, StringComparison.Ordinal);
        Assert.Contains("THROW 51128, 'Command approval rows do not match one exact execution ownership chain.'", schema, StringComparison.Ordinal);
        Assert.Contains(
            "WITH CHECK CHECK CONSTRAINT\n    CK_AgentCommandApprovalRequests_Lifecycle",
            schema.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredLlmTokenAccountingContract_IsExactVersionedAndDoesNotFabricateHistoricalUsage()
    {
        var validatorType = GetValidatorType();
        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Where(value =>
                GetProperty<string>(value, "Table") is "AgentRunAttempts" or "AgentLlmDispatchAttempts")
            .ToDictionary(
                value => (
                    Table: GetProperty<string>(value, "Table"),
                    Column: GetProperty<string>(value, "Column")));

        void AssertColumnContract(
            string table,
            string column,
            string type,
            short maxLength,
            byte scale,
            bool nullable)
        {
            var specification = columns[(table, column)];
            Assert.Equal(type, GetProperty<string>(specification, "Type"));
            Assert.Equal(maxLength, GetProperty<short>(specification, "MaxLength"));
            Assert.Equal(scale, GetProperty<byte>(specification, "Scale"));
            Assert.Equal(nullable, GetProperty<bool>(specification, "Nullable"));
            Assert.False(GetProperty<bool>(specification, "Identity"));
        }

        AssertColumnContract("AgentRunAttempts", "LlmTokenAccountingVersion", "smallint", 2, 0, false);
        foreach (var column in new[]
                 {
                     "MaxLlmInputTokens",
                     "MaxLlmOutputTokens",
                     "MaxLlmTotalTokens",
                     "ReservedLlmInputTokens",
                     "ReservedLlmOutputTokens",
                     "ReservedLlmTotalTokens",
                     "ConsumedLlmInputTokens",
                     "ConsumedLlmOutputTokens",
                     "ConsumedLlmTotalTokens"
                 })
        {
            AssertColumnContract("AgentRunAttempts", column, "bigint", 8, 0, false);
        }

        AssertColumnContract("AgentLlmDispatchAttempts", "LlmTokenAccountingVersion", "smallint", 2, 0, false);
        AssertColumnContract("AgentLlmDispatchAttempts", "TokenAccountingState", "tinyint", 1, 0, true);
        foreach (var column in new[]
                 {
                     "ReservedInputTokens",
                     "ReservedOutputTokens",
                     "ReservedTotalTokens",
                     "InputTokens",
                     "OutputTokens",
                     "TotalTokens"
                 })
        {
            AssertColumnContract("AgentLlmDispatchAttempts", column, "bigint", 8, 0, true);
        }
        AssertColumnContract(
            "AgentLlmDispatchAttempts",
            "TokenUsageSettledAt",
            "datetimeoffset",
            10,
            7,
            true);

        var checks = GetStaticValues(validatorType, "RequiredChecks")
            .Where(value =>
                GetProperty<string>(value, "Name") is
                    "CK_AgentRunAttempts_LlmBudget" or
                    "CK_AgentLlmDispatchAttempts_TokenAccounting")
            .ToDictionary(
                value => GetProperty<string>(value, "Name"),
                value => GetProperty<string>(value, "NormalizedDefinition"),
                StringComparer.Ordinal);
        Assert.Equal(2, checks.Count);
        Assert.Equal(
            NormalizePredicate("""
                MaxLlmDispatches >= 0 AND
                AuthorizedLlmDispatches >= 0 AND
                AuthorizedLlmDispatches <= MaxLlmDispatches AND
                LlmTokenAccountingVersion IN (0, 1) AND
                MaxLlmInputTokens >= 0 AND
                MaxLlmOutputTokens >= 0 AND
                MaxLlmTotalTokens >= 0 AND
                MaxLlmTotalTokens - MaxLlmInputTokens <= MaxLlmOutputTokens AND
                ReservedLlmInputTokens >= 0 AND
                ReservedLlmOutputTokens >= 0 AND
                ReservedLlmTotalTokens >= 0 AND
                ReservedLlmInputTokens <= ReservedLlmTotalTokens AND
                ReservedLlmOutputTokens = ReservedLlmTotalTokens - ReservedLlmInputTokens AND
                ConsumedLlmInputTokens >= 0 AND
                ConsumedLlmOutputTokens >= 0 AND
                ConsumedLlmTotalTokens >= 0 AND
                ConsumedLlmInputTokens <= ConsumedLlmTotalTokens AND
                ConsumedLlmOutputTokens = ConsumedLlmTotalTokens - ConsumedLlmInputTokens AND
                ConsumedLlmInputTokens <= MaxLlmInputTokens AND
                ReservedLlmInputTokens <= MaxLlmInputTokens - ConsumedLlmInputTokens AND
                ConsumedLlmOutputTokens <= MaxLlmOutputTokens AND
                ReservedLlmOutputTokens <= MaxLlmOutputTokens - ConsumedLlmOutputTokens AND
                ConsumedLlmTotalTokens <= MaxLlmTotalTokens AND
                ReservedLlmTotalTokens <= MaxLlmTotalTokens - ConsumedLlmTotalTokens AND
                (
                    (LlmTokenAccountingVersion = 0 AND
                        MaxLlmInputTokens = 0 AND MaxLlmOutputTokens = 0 AND MaxLlmTotalTokens = 0 AND
                        ReservedLlmInputTokens = 0 AND ReservedLlmOutputTokens = 0 AND ReservedLlmTotalTokens = 0 AND
                        ConsumedLlmInputTokens = 0 AND ConsumedLlmOutputTokens = 0 AND ConsumedLlmTotalTokens = 0) OR
                    (LlmTokenAccountingVersion = 1 AND MaxLlmDispatches > 0 AND
                        MaxLlmInputTokens > 0 AND MaxLlmOutputTokens > 0 AND MaxLlmTotalTokens > 0)
                )
                """),
            checks["CK_AgentRunAttempts_LlmBudget"]);
        Assert.Equal(
            NormalizePredicate("""
                (LlmTokenAccountingVersion = 0 AND
                    TokenAccountingState IS NULL AND
                    ReservedInputTokens IS NULL AND ReservedOutputTokens IS NULL AND ReservedTotalTokens IS NULL AND
                    InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                    TokenUsageSettledAt IS NULL) OR
                (LlmTokenAccountingVersion = 1 AND
                    TokenAccountingState IN (0, 1, 2) AND
                    ReservedInputTokens >= 0 AND ReservedOutputTokens >= 0 AND ReservedTotalTokens > 0 AND
                    ReservedInputTokens <= ReservedTotalTokens AND
                    ReservedOutputTokens = ReservedTotalTokens - ReservedInputTokens AND
                    (
                        (TokenAccountingState = 0 AND Status IN (0, 4, 5) AND
                            InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                            TokenUsageSettledAt IS NULL) OR
                        (TokenAccountingState = 1 AND Status IN (1, 2, 3, 4) AND
                            InputTokens IS NOT NULL AND OutputTokens IS NOT NULL AND TotalTokens IS NOT NULL AND
                            InputTokens >= 0 AND OutputTokens >= 0 AND TotalTokens >= 0 AND
                            InputTokens <= TotalTokens AND OutputTokens = TotalTokens - InputTokens AND
                            InputTokens <= ReservedInputTokens AND OutputTokens <= ReservedOutputTokens AND
                            TotalTokens <= ReservedTotalTokens AND TokenUsageSettledAt IS NOT NULL) OR
                        (TokenAccountingState = 2 AND Status = 4 AND
                            InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                            TokenUsageSettledAt IS NULL AND
                            ((FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_buffer_admission' AND
                              ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_buffer_unavailable') OR
                             (FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_body_limit' AND
                              ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_body_too_large')))
                    ))
                """),
            checks["CK_AgentLlmDispatchAttempts_TokenAccounting"]);

        var defaults = GetStaticValues(validatorType, "RequiredDefaults")
            .Where(value =>
                GetProperty<string>(value, "Table") is "AgentRunAttempts" or "AgentLlmDispatchAttempts")
            .ToArray();
        var expectedRunDefaults = new[]
        {
            "MaxLlmDispatches",
            "AuthorizedLlmDispatches",
            "LlmTokenAccountingVersion",
            "MaxLlmInputTokens",
            "MaxLlmOutputTokens",
            "MaxLlmTotalTokens",
            "ReservedLlmInputTokens",
            "ReservedLlmOutputTokens",
            "ReservedLlmTotalTokens",
            "ConsumedLlmInputTokens",
            "ConsumedLlmOutputTokens",
            "ConsumedLlmTotalTokens"
        };
        var runDefaults = defaults
            .Where(value => GetProperty<string>(value, "Table") == "AgentRunAttempts")
            .ToArray();
        Assert.Equal(
            expectedRunDefaults.Order(StringComparer.Ordinal),
            runDefaults.Select(value => GetProperty<string>(value, "Column")).Order(StringComparer.Ordinal));
        Assert.All(runDefaults, value => Assert.Equal("0", GetProperty<string>(value, "NormalizedDefinition")));
        var dispatchDefault = Assert.Single(
            defaults,
            value => GetProperty<string>(value, "Table") == "AgentLlmDispatchAttempts");
        Assert.Equal("LlmTokenAccountingVersion", GetProperty<string>(dispatchDefault, "Column"));
        Assert.Equal("0", GetProperty<string>(dispatchDefault, "NormalizedDefinition"));

        var procedures = Assert.IsType<string[]>(validatorType.GetField(
            "RequiredProcedures",
            BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        Assert.Contains("FreezeAgentRunAttemptLlmBudget", procedures, StringComparer.Ordinal);
        var fragments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(validatorType.GetField(
            "RequiredProcedureDefinitionFragments",
            BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        var freezeFragments = fragments["FreezeAgentRunAttemptLlmBudget"];
        Assert.Contains("@MaxLlmTotalTokens - @MaxLlmInputTokens > @MaxLlmOutputTokens", freezeFragments);
        Assert.Contains("r.AuthorizedLlmDispatches = 0", freezeFragments);
        Assert.Contains("r.ReservedLlmInputTokens = 0 AND r.ReservedLlmOutputTokens = 0 AND r.ReservedLlmTotalTokens = 0", freezeFragments);
        Assert.Contains("THROW 51047", freezeFragments);
        Assert.Contains("THROW 51049", freezeFragments);

        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        Assert.Contains(
            "Drain active legacy run attempts with LLM dispatch history before enabling durable token accounting.",
            schema,
            StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE agent.AgentLlmDispatchAttempts ADD InputTokens bigint NULL;", schema, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE agent.AgentLlmDispatchAttempts ADD OutputTokens bigint NULL;", schema, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE agent.AgentLlmDispatchAttempts ADD TotalTokens bigint NULL;", schema, StringComparison.Ordinal);
        foreach (var usageColumn in new[] { "InputTokens", "OutputTokens", "TotalTokens" })
        {
            Assert.DoesNotMatch(
                new Regex($@"(?im)(?<![A-Za-z0-9_]){Regex.Escape(usageColumn)}\s*=\s*0\b"),
                schema);
        }
    }

    [Fact]
    public void RequiredLlmTokenReservationRecoveryContract_IsExactImmutableAndFailClosed()
    {
        var validatorType = GetValidatorType();
        var tables = Assert.IsType<string[]>(validatorType.GetField(
            "RequiredTables",
            BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        Assert.Contains("AgentLlmTokenReservationRecoveries", tables, StringComparer.Ordinal);

        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Where(value => GetProperty<string>(value, "Table") ==
                "AgentLlmTokenReservationRecoveries")
            .Select(value => (
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Scale: GetProperty<byte>(value, "Scale"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Identity: GetProperty<bool>(value, "Identity"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .ToArray();
        Assert.Equal(
            new (string Column, string Type, short MaxLength, byte Scale, bool Nullable,
                bool Identity, string? Collation)[]
            {
                ("RecoveryId", "uniqueidentifier", 16, 0, false, false, null),
                ("RunAttemptId", "uniqueidentifier", 16, 0, false, false, null),
                ("OperationId", "uniqueidentifier", 16, 0, false, false, null),
                ("DispatchNo", "int", 4, 0, false, false, null),
                ("RecoveryContractVersion", "smallint", 2, 0, false, false, null),
                ("HandlerVersion", "nvarchar", 256, 0, false, false, "Latin1_General_100_BIN2"),
                ("OperationInputHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
                ("RequestHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
                ("ExpectedRunAttemptFencingToken", "bigint", 8, 0, false, false, null),
                ("ExpectedDispatchFencingToken", "bigint", 8, 0, false, false, null),
                ("ReservedInputTokens", "bigint", 8, 0, false, false, null),
                ("ReservedOutputTokens", "bigint", 8, 0, false, false, null),
                ("ReservedTotalTokens", "bigint", 8, 0, false, false, null),
                ("RunReservedInputTokensBefore", "bigint", 8, 0, false, false, null),
                ("RunReservedOutputTokensBefore", "bigint", 8, 0, false, false, null),
                ("RunReservedTotalTokensBefore", "bigint", 8, 0, false, false, null),
                ("RunReservedInputTokensAfter", "bigint", 8, 0, false, false, null),
                ("RunReservedOutputTokensAfter", "bigint", 8, 0, false, false, null),
                ("RunReservedTotalTokensAfter", "bigint", 8, 0, false, false, null),
                ("FailureClass", "nvarchar", 256, 0, false, false, "Latin1_General_100_BIN2"),
                ("ErrorCode", "nvarchar", 512, 0, false, false, "Latin1_General_100_BIN2"),
                ("ApprovalEvidenceSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
                ("ChangeTicketSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
                ("ActorSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
                ("ApprovalIssuedAt", "datetimeoffset", 10, 7, false, false, null),
                ("ApprovalExpiresAt", "datetimeoffset", 10, 7, false, false, null),
                ("AppliedAt", "datetimeoffset", 10, 7, false, false, null)
            },
            columns);

        var indexes = GetStaticValues(validatorType, "RequiredIndexes")
            .Where(value => GetProperty<string>(value, "Table") ==
                "AgentLlmTokenReservationRecoveries")
            .Select(value => (
                Name: GetProperty<string>(value, "Name"),
                Unique: GetProperty<bool>(value, "Unique"),
                PrimaryKey: GetProperty<bool>(value, "PrimaryKey"),
                Type: GetProperty<byte>(value, "Type"),
                KeyColumns: GetProperty<string[]>(value, "KeyColumns")))
            .ToArray();
        Assert.Equal(2, indexes.Length);
        Assert.Equal("PK_AgentLlmTokenReservationRecoveries", indexes[0].Name);
        Assert.True(indexes[0].Unique);
        Assert.True(indexes[0].PrimaryKey);
        Assert.Equal((byte)1, indexes[0].Type);
        Assert.Equal(["RecoveryId"], indexes[0].KeyColumns);
        Assert.Equal("UQ_AgentLlmTokenReservationRecoveries_Dispatch", indexes[1].Name);
        Assert.True(indexes[1].Unique);
        Assert.False(indexes[1].PrimaryKey);
        Assert.Equal((byte)2, indexes[1].Type);
        Assert.Equal(["OperationId", "DispatchNo"], indexes[1].KeyColumns);

        var checks = GetStaticValues(validatorType, "RequiredChecks")
            .Where(value => GetProperty<string>(value, "Table") ==
                "AgentLlmTokenReservationRecoveries")
            .ToDictionary(
                value => GetProperty<string>(value, "Name"),
                value => GetProperty<string>(value, "NormalizedDefinition"),
                StringComparer.Ordinal);
        Assert.Equal(11, checks.Count);
        Assert.Equal(
            NormalizePredicate(
                "RecoveryContractVersion = 1 AND HandlerVersion = N'semantic-kernel-json/v10'"),
            checks["CK_AgentLlmTokenReservationRecoveries_Contract"]);
        Assert.Equal(
            NormalizePredicate("DispatchNo > 0"),
            checks["CK_AgentLlmTokenReservationRecoveries_DispatchNo"]);
        Assert.Equal(
            NormalizePredicate(
                "ExpectedRunAttemptFencingToken > 0 AND ExpectedDispatchFencingToken > 0"),
            checks["CK_AgentLlmTokenReservationRecoveries_Fencing"]);
        Assert.Contains(
            "runreservedtotaltokensafter=runreservedtotaltokensbefore-reservedtotaltokens",
            checks["CK_AgentLlmTokenReservationRecoveries_Reservation"],
            StringComparison.Ordinal);
        Assert.Equal(
            NormalizePredicate("""
                (FailureClass = N'local_request_buffer_admission' AND
                    ErrorCode = N'request_buffer_unavailable') OR
                (FailureClass = N'local_request_body_limit' AND
                    ErrorCode = N'request_body_too_large')
                """),
            checks["CK_AgentLlmTokenReservationRecoveries_Failure"]);
        Assert.Equal(
            NormalizePredicate("""
                ApprovalIssuedAt <= AppliedAt AND
                AppliedAt < ApprovalExpiresAt AND
                ApprovalExpiresAt <= DATEADD(SECOND, 86400, ApprovalIssuedAt)
                """),
            checks["CK_AgentLlmTokenReservationRecoveries_ApprovalWindow"]);
        foreach (var hashCheck in new[]
                 {
                     "CK_AgentLlmTokenReservationRecoveries_OperationInputHash",
                     "CK_AgentLlmTokenReservationRecoveries_RequestHash",
                     "CK_AgentLlmTokenReservationRecoveries_ApprovalEvidenceSha256",
                     "CK_AgentLlmTokenReservationRecoveries_ChangeTicketSha256",
                     "CK_AgentLlmTokenReservationRecoveries_ActorSha256"
                 })
        {
            Assert.Contains("datalength", checks[hashCheck], StringComparison.Ordinal);
            Assert.Contains("notlike'%[^0-9a-f]%'collatelatin1_general_100_bin2",
                checks[hashCheck], StringComparison.Ordinal);
        }

        var foreignKeys = GetStaticValues(validatorType, "RequiredForeignKeys")
            .Where(value => GetProperty<string>(value, "Table") ==
                "AgentLlmTokenReservationRecoveries")
            .ToDictionary(value => GetProperty<string>(value, "Name"), StringComparer.Ordinal);
        Assert.Equal(2, foreignKeys.Count);
        var runForeignKey = foreignKeys["FK_AgentLlmTokenReservationRecoveries_RunAttempt"];
        Assert.Equal(["RunAttemptId"], GetProperty<string[]>(runForeignKey, "ParentColumns"));
        Assert.Equal("AgentRunAttempts", GetProperty<string>(runForeignKey, "ReferencedTable"));
        Assert.Equal(["RunAttemptId"], GetProperty<string[]>(runForeignKey, "ReferencedColumns"));
        var dispatchForeignKey = foreignKeys["FK_AgentLlmTokenReservationRecoveries_Dispatch"];
        Assert.Equal(
            ["OperationId", "DispatchNo"],
            GetProperty<string[]>(dispatchForeignKey, "ParentColumns"));
        Assert.Equal(
            "AgentLlmDispatchAttempts",
            GetProperty<string>(dispatchForeignKey, "ReferencedTable"));
        Assert.Equal(
            ["OperationId", "DispatchNo"],
            GetProperty<string[]>(dispatchForeignKey, "ReferencedColumns"));

        var procedures = Assert.IsType<string[]>(validatorType.GetField(
            "RequiredProcedures",
            BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        Assert.Contains(
            "ReleaseAgentLlmPreDispatchTokenReservation",
            procedures,
            StringComparer.Ordinal);
        var fragments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(
            validatorType.GetField(
                "RequiredProcedureDefinitionFragments",
                BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        var releaseFragments = fragments["ReleaseAgentLlmPreDispatchTokenReservation"];
        foreach (var fragment in new[]
                 {
                     "SET XACT_ABORT ON",
                     "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                     "@HandlerVersion nvarchar(256)",
                     "@OperationInputHash varchar(128)",
                     "@RequestHash varchar(128)",
                     "@FailureClass nvarchar(256)",
                     "@ErrorCode nvarchar(512)",
                     "@RecoveryContractVersion <> 1",
                     "@HandlerVersion COLLATE Latin1_General_100_BIN2 <> N'semantic-kernel-json/v10'",
                     "@ApprovalExpiresAt > DATEADD(SECOND, 86400, @ApprovalIssuedAt)",
                     "FROM agent.AgentRunAttempts WITH (UPDLOCK, HOLDLOCK)",
                     "FROM agent.AgentLlmOperations WITH (UPDLOCK, HOLDLOCK)",
                     "FROM agent.AgentLlmDispatchAttempts WITH (UPDLOCK, HOLDLOCK)",
                     "@OperationStatus IS NULL OR @OperationStatus <> 4",
                     "@DispatchStatus <> 4",
                     "@DispatchAccountingState <> 0",
                     "@PersistedOperationInputHash COLLATE Latin1_General_100_BIN2 <> @OperationInputHash",
                     "@DispatchRequestHash COLLATE Latin1_General_100_BIN2 <> @RequestHash",
                     "SET @Now = SYSUTCDATETIME()",
                     "@ApprovalIssuedAt > @Now OR @Now >= @ApprovalExpiresAt",
                     "SET TokenAccountingState = 2",
                     "INSERT agent.AgentLlmTokenReservationRecoveries",
                     "IF XACT_STATE() <> 0 ROLLBACK TRANSACTION"
                 })
        {
            Assert.Contains(fragment, releaseFragments);
        }
    }

    [Fact]
    public void LlmTokenReservationRecoveryProcedure_RevalidatesApprovalAfterLocksAndPreservesReplay()
    {
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "ReleaseAgentLlmPreDispatchTokenReservation");

        var existingRecoveryLookup = procedure.IndexOf(
            "WHERE RecoveryId = @RecoveryId;",
            StringComparison.Ordinal);
        var idempotentReturn = procedure.IndexOf(
            "SELECT CAST(0 AS bit) AS WasApplied",
            StringComparison.Ordinal);
        var dispatchLock = procedure.IndexOf(
            "FROM agent.AgentLlmDispatchAttempts WITH (UPDLOCK, HOLDLOCK)",
            StringComparison.Ordinal);
        var refreshNow = procedure.IndexOf(
            "SET @Now = SYSUTCDATETIME();",
            StringComparison.Ordinal);
        var currentApprovalCheck = procedure.IndexOf(
            "IF @ApprovalIssuedAt > @Now OR @Now >= @ApprovalExpiresAt",
            StringComparison.Ordinal);
        var runMutation = procedure.IndexOf(
            "UPDATE agent.AgentRunAttempts",
            StringComparison.Ordinal);

        Assert.True(existingRecoveryLookup >= 0);
        Assert.True(idempotentReturn > existingRecoveryLookup);
        Assert.True(dispatchLock > idempotentReturn);
        Assert.True(refreshNow > dispatchLock);
        Assert.True(currentApprovalCheck > refreshNow);
        Assert.True(runMutation > currentApprovalCheck);
        Assert.DoesNotContain(
            "DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME()",
            procedure,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TokenLedgerAuditorRole_HasExactReadSurfaceAndExplicitMutationDenies()
    {
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());

        Assert.Contains(
            "CREATE ROLE coding_agent_llm_token_ledger_auditor AUTHORIZATION dbo;",
            schema,
            StringComparison.Ordinal);
        foreach (var table in new[]
                 {
                     "AgentRunAttempts",
                     "AgentLlmOperations",
                     "AgentLlmDispatchAttempts",
                     "AgentLlmTokenReservationRecoveries"
                 })
        {
            Assert.Contains(
                $"GRANT SELECT ON OBJECT::agent.{table} TO coding_agent_llm_token_ledger_auditor;",
                schema,
                StringComparison.Ordinal);
            Assert.Contains(
                $"ON OBJECT::agent.{table} TO coding_agent_llm_token_ledger_auditor;",
                schema,
                StringComparison.Ordinal);
        }
        Assert.Contains(
            "DENY ALTER, CONTROL, DELETE, EXECUTE, INSERT, TAKE OWNERSHIP, UPDATE\n    ON SCHEMA::agent TO coding_agent_llm_token_ledger_auditor;",
            schema.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "GRANT EXECUTE ON OBJECT::agent.",
            string.Join(
                '\n',
                schema.ReplaceLineEndings("\n")
                    .Split('\n')
                    .Where(line => line.Contains("coding_agent_llm_token_ledger_auditor", StringComparison.Ordinal) &&
                                   line.Contains("GRANT EXECUTE", StringComparison.Ordinal))),
            StringComparison.Ordinal);
        Assert.Contains(
            "CREATE PROCEDURE, CREATE ROLE, CREATE TABLE, CREATE USER, DELETE, EXECUTE, INSERT, UPDATE\n    TO coding_agent_llm_token_ledger_auditor;",
            schema.ReplaceLineEndings("\n"),
            StringComparison.Ordinal);
    }
    [Fact]
    public void RequiredRunWriterArtifactIdentity_IsNullableForLegacyRowsButStrictlyPaired()
    {
        var validatorType = GetValidatorType();
        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .Where(column => column.Table == "AgentRunAttempts" &&
                column.Column.StartsWith("WriterArtifact", StringComparison.Ordinal))
            .ToArray();

        Assert.Collection(
            columns,
            schema =>
            {
                Assert.Equal("WriterArtifactSchemaVersion", schema.Column);
                Assert.Equal("smallint", schema.Type);
                Assert.Equal(2, schema.MaxLength);
                Assert.True(schema.Nullable);
                Assert.Null(schema.Collation);
            },
            digest =>
            {
                Assert.Equal("WriterArtifactSha256", digest.Column);
                Assert.Equal("char", digest.Type);
                Assert.Equal(64, digest.MaxLength);
                Assert.True(digest.Nullable);
                Assert.Equal("Latin1_General_100_BIN2", digest.Collation);
            });

        var check = Assert.Single(GetStaticValues(validatorType, "RequiredChecks")
, value =>
                GetProperty<string>(value, "Table") == "AgentRunAttempts" &&
                GetProperty<string>(value, "Name") == "CK_AgentRunAttempts_WriterArtifactIdentity");
        var definition = GetProperty<string>(check, "NormalizedDefinition");
        Assert.Contains("writerartifactschemaversionisnullandwriterartifactsha256isnull", definition, StringComparison.Ordinal);
        Assert.Contains("writerartifactschemaversionisnotnullandwriterartifactsha256isnotnull", definition, StringComparison.Ordinal);
        Assert.Contains("writerartifactschemaversion=1", definition, StringComparison.Ordinal);
        Assert.Contains("writerartifactsha256notlike'%[^0-9a-f]%'collatelatin1_general_100_bin2", definition, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredCommandToolArtifactIdentity_IsNullableForHistoryButRequiredBySchemaThree()
    {
        var validatorType = GetValidatorType();
        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .Where(column => column.Table == "AgentActionOperations" &&
                column.Column.StartsWith("CommandToolArtifact", StringComparison.Ordinal))
            .ToArray();

        Assert.Collection(
            columns,
            schema =>
            {
                Assert.Equal("CommandToolArtifactSchemaVersion", schema.Column);
                Assert.Equal("smallint", schema.Type);
                Assert.Equal(2, schema.MaxLength);
                Assert.True(schema.Nullable);
                Assert.Null(schema.Collation);
            },
            digest =>
            {
                Assert.Equal("CommandToolArtifactSha256", digest.Column);
                Assert.Equal("char", digest.Type);
                Assert.Equal(64, digest.MaxLength);
                Assert.True(digest.Nullable);
                Assert.Equal("Latin1_General_100_BIN2", digest.Collation);
            });

        var check = Assert.Single(GetStaticValues(validatorType, "RequiredChecks"), value =>
            GetProperty<string>(value, "Table") == "AgentActionOperations" &&
            GetProperty<string>(value, "Name") ==
                "CK_AgentActionOperations_CommandExecutionContract");
        var definition = GetProperty<string>(check, "NormalizedDefinition");
        Assert.Contains("commandexecutioncontractschemaversion=1", definition, StringComparison.Ordinal);
        Assert.Contains("commandexecutioncontractschemaversion=2", definition, StringComparison.Ordinal);
        Assert.Contains("commandexecutioncontractschemaversion=3", definition, StringComparison.Ordinal);
        Assert.Contains("commandexecutioncontractschemaversion=6", definition, StringComparison.Ordinal);
        Assert.Contains("commandexecutioncontractschemaversion=7", definition, StringComparison.Ordinal);
        Assert.Contains("commandexecutioncontractschemaversion=8", definition, StringComparison.Ordinal);
        Assert.Contains("command-execution-environment/docker/v9", definition, StringComparison.Ordinal);
        Assert.Contains("command-execution-environment/docker/v10", definition, StringComparison.Ordinal);
        Assert.Contains("command-execution-environment/docker/v11", definition, StringComparison.Ordinal);
        Assert.Contains("command-target-environment/v4", definition, StringComparison.Ordinal);
        Assert.Contains("command-target-environment/v5", definition, StringComparison.Ordinal);
        Assert.Contains("command-target-environment/v6", definition, StringComparison.Ordinal);
        Assert.Contains("commandtoolartifactschemaversion=1", definition, StringComparison.Ordinal);
        Assert.Contains("commandtoolartifactsha256notlike'%[^0-9a-f]%'collatelatin1_general_100_bin2", definition, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredIndexes_IncludeResultPrimaryKeyAndCheckpointGenerationUniqueness()
    {
        var indexes = GetStaticValues(GetValidatorType(), "RequiredIndexes")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Name: GetProperty<string>(value, "Name"),
                Unique: GetProperty<bool>(value, "Unique"),
                PrimaryKey: GetProperty<bool>(value, "PrimaryKey"),
                Type: GetProperty<byte>(value, "Type"),
                KeyColumns: GetProperty<string[]>(value, "KeyColumns")))
            .ToArray();

        Assert.Contains(indexes, index =>
            index.Table == "AgentDeveloperSessionResults" &&
            index.Name == "PK_AgentDeveloperSessionResults" &&
            index.Unique && index.PrimaryKey && index.Type == 1 &&
            index.KeyColumns.SequenceEqual(["SessionId"]));
        Assert.Contains(indexes, index =>
            index.Table == "AgentDeveloperSessionCheckpoints" &&
            index.Name == "UQ_AgentDeveloperSessionCheckpoints_Generation" &&
            index.Unique && !index.PrimaryKey && index.Type == 2 &&
            index.KeyColumns.SequenceEqual(["SessionId", "SessionGeneration"]));
    }

    [Fact]
    public void RequiredForeignKeys_IncludeOrderedCompletionGenerationCoupling()
    {
        var foreignKeys = GetStaticValues(GetValidatorType(), "RequiredForeignKeys")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Name: GetProperty<string>(value, "Name"),
                ParentColumns: GetProperty<string[]>(value, "ParentColumns"),
                ReferencedSchema: GetProperty<string>(value, "ReferencedSchema"),
                ReferencedTable: GetProperty<string>(value, "ReferencedTable"),
                ReferencedColumns: GetProperty<string[]>(value, "ReferencedColumns")))
            .ToArray();

        Assert.Contains(foreignKeys, foreignKey =>
            foreignKey.Table == "AgentDeveloperSessionResults" &&
            foreignKey.Name == "FK_AgentDeveloperSessionResults_CheckpointGeneration" &&
            foreignKey.ParentColumns.SequenceEqual(["SessionId", "SessionGeneration"]) &&
            foreignKey.ReferencedSchema == "agent" &&
            foreignKey.ReferencedTable == "AgentDeveloperSessionCheckpoints" &&
            foreignKey.ReferencedColumns.SequenceEqual(["SessionId", "SessionGeneration"]));
    }

    [Fact]
    public void RequiredChecks_StaticInitializationIncludesDeveloperSessionStepConstraints()
    {
        var validatorType = GetValidatorType();
        var field = validatorType.GetField(
            "RequiredChecks",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(field);
        var values = Assert.IsAssignableFrom<IEnumerable>(field.GetValue(null));
        var checks = values.Cast<object>()
            .Select(value => (
                Table: GetStringProperty(value, "Table"),
                Name: GetStringProperty(value, "Name"),
                Definition: GetStringProperty(value, "NormalizedDefinition")))
            .ToArray();

        Assert.Contains(checks, check =>
            check.Table == "AgentDeveloperSessionSteps" &&
            check.Name == "CK_AgentDeveloperSessionSteps_State" &&
            check.Definition == "state>=0andstate<=1");
        Assert.Contains(checks, check =>
            check.Table == "AgentDeveloperSessionSteps" &&
            check.Name == "CK_AgentDeveloperSessionSteps_CompletionState" &&
            !string.IsNullOrWhiteSpace(check.Definition));
        Assert.Contains(checks, check =>
            check.Table == "AgentDeveloperSessionSteps" &&
            check.Name == "CK_AgentDeveloperSessionSteps_Counters" &&
            !string.IsNullOrWhiteSpace(check.Definition));
        Assert.Contains(checks, check =>
            check.Table == "AgentDeveloperSessionResults" &&
            check.Name == "CK_AgentDeveloperSessionResults_SchemaVersion" &&
            check.Definition == "schemaversion>0");
        Assert.Contains(checks, check =>
            check.Table == "AgentDeveloperSessionResults" &&
            check.Name == "CK_AgentDeveloperSessionResults_HashFormat" &&
            check.Definition == "patchhashnotlike'%[^0-9a-f]%'collatelatin1_general_100_bin2");
        Assert.Contains(checks, check =>
            check.Table == "AgentDeveloperSessionResults" &&
            check.Name == "CK_AgentDeveloperSessionResults_PayloadLimit" &&
            check.Definition == "datalengthpatchpayload<=4000000");
        Assert.Contains(checks, check =>
            check.Table == "AgentDeveloperSessionResults" &&
            check.Name == "CK_AgentDeveloperSessionResults_Fencing" &&
            check.Definition == "lastfencingtoken>0");
    }

    [Fact]
    public void RequiredDeveloperToolSessionContract_IsNullableOnlyAsAnExactAllNullLegacyEnvelope()
    {
        var validatorType = GetValidatorType();
        var columns = GetStaticValues(validatorType, "RequiredColumns")
            .Select(value => (
                Table: GetProperty<string>(value, "Table"),
                Column: GetProperty<string>(value, "Column"),
                Type: GetProperty<string>(value, "Type"),
                MaxLength: GetProperty<short>(value, "MaxLength"),
                Nullable: GetProperty<bool>(value, "Nullable"),
                Collation: GetNullableStringProperty(value, "Collation")))
            .Where(column => column.Table == "AgentDeveloperSessionCheckpoints" &&
                (column.Column.StartsWith("ToolSession", StringComparison.Ordinal) ||
                 column.Column == "ToolCatalogSha256"))
            .ToArray();

        Assert.Collection(
            columns,
            schema =>
            {
                Assert.Equal("ToolSessionContractSchemaVersion", schema.Column);
                Assert.Equal("smallint", schema.Type);
                Assert.Equal(2, schema.MaxLength);
                Assert.True(schema.Nullable);
                Assert.Null(schema.Collation);
            },
            protocol =>
            {
                Assert.Equal("ToolSessionProtocolId", protocol.Column);
                Assert.Equal("nvarchar", protocol.Type);
                Assert.Equal(256, protocol.MaxLength);
                Assert.True(protocol.Nullable);
                Assert.Equal("Latin1_General_100_BIN2", protocol.Collation);
            },
            provider =>
            {
                Assert.Equal("ToolSessionProviderId", provider.Column);
                Assert.Equal("nvarchar", provider.Type);
                Assert.Equal(256, provider.MaxLength);
                Assert.True(provider.Nullable);
                Assert.Equal("Latin1_General_100_BIN2", provider.Collation);
            },
            catalog =>
            {
                Assert.Equal("ToolCatalogSha256", catalog.Column);
                Assert.Equal("char", catalog.Type);
                Assert.Equal(64, catalog.MaxLength);
                Assert.True(catalog.Nullable);
                Assert.Equal("Latin1_General_100_BIN2", catalog.Collation);
            });

        var check = Assert.Single(GetStaticValues(validatorType, "RequiredChecks"), value =>
            GetProperty<string>(value, "Table") == "AgentDeveloperSessionCheckpoints" &&
            GetProperty<string>(value, "Name") ==
                "CK_AgentDeveloperSessionCheckpoints_ToolSessionContract");
        Assert.Equal(
            NormalizePredicate(CreateDeveloperToolSessionContractPredicate("=")),
            GetProperty<string>(check, "NormalizedDefinition"));
    }

    public static TheoryData<string, string, string> WriterArtifactProvenanceColumns => new()
    {
        {
            "AgentActionOperations",
            "PreparedWriterArtifactSchemaVersion",
            "CK_AgentActionOperations_PreparedWriterArtifactIdentity"
        },
        {
            "AgentActionOperations",
            "PreparedWriterArtifactSha256",
            "CK_AgentActionOperations_PreparedWriterArtifactIdentity"
        },
        {
            "AgentActionOperations",
            "DispatchWriterArtifactSchemaVersion",
            "CK_AgentActionOperations_DispatchWriterArtifactIdentity"
        },
        {
            "AgentActionOperations",
            "DispatchWriterArtifactSha256",
            "CK_AgentActionOperations_DispatchWriterArtifactIdentity"
        },
        {
            "AgentActionObservations",
            "WriterArtifactSchemaVersion",
            "CK_AgentActionObservations_WriterArtifactIdentity"
        },
        {
            "AgentActionObservations",
            "WriterArtifactSha256",
            "CK_AgentActionObservations_WriterArtifactIdentity"
        }
    };

    public static TheoryData<string, string, string, string> WriterArtifactDigestColumns => new()
    {
        {
            "AgentActionOperations",
            "PreparedWriterArtifactSchemaVersion",
            "PreparedWriterArtifactSha256",
            "CK_AgentActionOperations_PreparedWriterArtifactIdentity"
        },
        {
            "AgentActionOperations",
            "DispatchWriterArtifactSchemaVersion",
            "DispatchWriterArtifactSha256",
            "CK_AgentActionOperations_DispatchWriterArtifactIdentity"
        },
        {
            "AgentActionObservations",
            "WriterArtifactSchemaVersion",
            "WriterArtifactSha256",
            "CK_AgentActionObservations_WriterArtifactIdentity"
        }
    };

    public static TheoryData<string, string> WriterArtifactIdentityChecks => new()
    {
        {
            "AgentActionOperations",
            "CK_AgentActionOperations_PreparedWriterArtifactIdentity"
        },
        {
            "AgentActionOperations",
            "CK_AgentActionOperations_DispatchWriterArtifactIdentity"
        },
        {
            "AgentActionObservations",
            "CK_AgentActionObservations_WriterArtifactIdentity"
        }
    };

    public static TheoryData<string> CommandToolArtifactColumns => new()
    {
        "CommandToolArtifactSchemaVersion",
        "CommandToolArtifactSha256"
    };

    [SqlServerConfiguredTheory]
    [MemberData(nameof(CommandToolArtifactColumns))]
    public async Task StartupValidator_RejectsMissingCommandToolArtifactColumn(string column)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.AgentActionOperations
                DROP CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            ALTER TABLE agent.AgentActionOperations DROP COLUMN {column};
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"missing agent.AgentActionOperations.{column}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsCommandToolArtifactDigestWithWrongCollation()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var predicate = await ScalarAsync<string>(
            connectionString,
            "SELECT definition FROM sys.check_constraints " +
            "WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations') " +
            "AND name = N'CK_AgentActionOperations_CommandExecutionContract';");
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.AgentActionOperations
                DROP CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            ALTER TABLE agent.AgentActionOperations ALTER COLUMN CommandToolArtifactSha256
                char(64) COLLATE Latin1_General_100_CI_AS NULL;
            ALTER TABLE agent.AgentActionOperations WITH CHECK ADD
                CONSTRAINT CK_AgentActionOperations_CommandExecutionContract CHECK ({predicate});
            ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT
                CK_AgentActionOperations_CommandExecutionContract;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "agent.AgentActionOperations.CommandToolArtifactSha256",
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains("COLLATE Latin1_General_100_BIN2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("COLLATE Latin1_General_100_CI_AS", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsCommandExecutionContractSchemaThreePredicateDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var predicate = await ScalarAsync<string>(
            connectionString,
            "SELECT definition FROM sys.check_constraints " +
            "WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations') " +
            "AND name = N'CK_AgentActionOperations_CommandExecutionContract';");
        var driftedPredicate = DriftSchemaThreeToolArtifactPredicate(predicate);
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.AgentActionOperations
                DROP CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            ALTER TABLE agent.AgentActionOperations WITH CHECK ADD
                CONSTRAINT CK_AgentActionOperations_CommandExecutionContract
                CHECK ({driftedPredicate});
            ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT
                CK_AgentActionOperations_CommandExecutionContract;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "CHECK_CONSTRAINT:AgentActionOperations:" +
                "CK_AgentActionOperations_CommandExecutionContract has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [MemberData(nameof(WriterArtifactProvenanceColumns))]
    public async Task StartupValidator_RejectsMissingWriterArtifactProvenanceColumn(
        string table,
        string column,
        string checkConstraint)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.{table} DROP CONSTRAINT {checkConstraint};
            ALTER TABLE agent.{table} DROP COLUMN {column};
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains($"missing agent.{table}.{column}", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [MemberData(nameof(WriterArtifactDigestColumns))]
    public async Task StartupValidator_RejectsWriterArtifactDigestColumnWithWrongCollation(
        string table,
        string schemaVersionColumn,
        string digestColumn,
        string checkConstraint)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var predicate = CreateWriterArtifactIdentityPredicate(
            schemaVersionColumn,
            digestColumn,
            "=");
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.{table} DROP CONSTRAINT {checkConstraint};
            ALTER TABLE agent.{table} ALTER COLUMN {digestColumn}
                char(64) COLLATE Latin1_General_100_CI_AS NULL;
            ALTER TABLE agent.{table} WITH CHECK ADD
                CONSTRAINT {checkConstraint} CHECK ({predicate});
            ALTER TABLE agent.{table} WITH CHECK CHECK CONSTRAINT {checkConstraint};
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains($"agent.{table}.{digestColumn}", exception.Message, StringComparison.Ordinal);
        Assert.Contains("COLLATE Latin1_General_100_BIN2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("COLLATE Latin1_General_100_CI_AS", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [MemberData(nameof(WriterArtifactIdentityChecks))]
    public async Task StartupValidator_RejectsMissingWriterArtifactIdentityCheck(
        string table,
        string checkConstraint)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            $"ALTER TABLE agent.{table} DROP CONSTRAINT {checkConstraint};");

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"missing CHECK_CONSTRAINT:{table}:{checkConstraint}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [MemberData(nameof(WriterArtifactIdentityChecks))]
    public async Task StartupValidator_RejectsUntrustedWriterArtifactIdentityCheck(
        string table,
        string checkConstraint)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.{table} NOCHECK CONSTRAINT {checkConstraint};
            ALTER TABLE agent.{table} CHECK CONSTRAINT {checkConstraint};
            """);
        Assert.Equal(
            1,
            await ScalarAsync<int>(
                connectionString,
                $"""
                SELECT COUNT(*)
                FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'agent.{table}')
                  AND name = N'{checkConstraint}'
                  AND is_disabled = 0
                  AND is_not_trusted = 1;
                """));

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"CHECK_CONSTRAINT:{table}:{checkConstraint} has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [MemberData(nameof(WriterArtifactDigestColumns))]
    public async Task StartupValidator_RejectsWriterArtifactIdentityCheckDefinitionDrift(
        string table,
        string schemaVersionColumn,
        string digestColumn,
        string checkConstraint)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var driftedPredicate = CreateWriterArtifactIdentityPredicate(
            schemaVersionColumn,
            digestColumn,
            ">=");
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.{table} DROP CONSTRAINT {checkConstraint};
            ALTER TABLE agent.{table} WITH CHECK ADD
                CONSTRAINT {checkConstraint} CHECK ({driftedPredicate});
            ALTER TABLE agent.{table} WITH CHECK CHECK CONSTRAINT {checkConstraint};
            """);
        Assert.Equal(
            1,
            await ScalarAsync<int>(
                connectionString,
                $"""
                SELECT COUNT(*)
                FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'agent.{table}')
                  AND name = N'{checkConstraint}'
                  AND is_disabled = 0
                  AND is_not_trusted = 0;
                """));

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"CHECK_CONSTRAINT:{table}:{checkConstraint} has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("ToolSessionContractSchemaVersion")]
    [InlineData("ToolSessionProtocolId")]
    [InlineData("ToolSessionProviderId")]
    [InlineData("ToolCatalogSha256")]
    public async Task StartupValidator_RejectsMissingDeveloperToolSessionContractColumn(string column)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints
                DROP CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints DROP COLUMN {column};
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"missing agent.AgentDeveloperSessionCheckpoints.{column}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsUntrustedDeveloperToolSessionContractCheck()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints
                NOCHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints
                CHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;
            """);
        Assert.Equal(
            1,
            await ScalarAsync<int>(
                connectionString,
                """
                SELECT COUNT(*)
                FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'agent.AgentDeveloperSessionCheckpoints')
                  AND name = N'CK_AgentDeveloperSessionCheckpoints_ToolSessionContract'
                  AND is_disabled = 0
                  AND is_not_trusted = 1;
                """));

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "CHECK_CONSTRAINT:AgentDeveloperSessionCheckpoints:" +
                "CK_AgentDeveloperSessionCheckpoints_ToolSessionContract has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsDeveloperToolSessionContractPredicateDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var driftedPredicate = CreateDeveloperToolSessionContractPredicate(">=");
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints
                DROP CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK ADD
                CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract
                CHECK ({driftedPredicate});
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK
                CHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "CHECK_CONSTRAINT:AgentDeveloperSessionCheckpoints:" +
                "CK_AgentDeveloperSessionCheckpoints_ToolSessionContract has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupValidator_RejectsDisabledOrUntrustedCancellationReceiptCheck(
        bool reenableWithoutTrust)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            "ALTER TABLE agent.AgentJobCancellationRequests " +
            "NOCHECK CONSTRAINT CK_AgentJobCancellationRequests_Fingerprint;" +
            (reenableWithoutTrust
                ? " ALTER TABLE agent.AgentJobCancellationRequests " +
                  "CHECK CONSTRAINT CK_AgentJobCancellationRequests_Fingerprint;"
                : string.Empty));

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "CHECK_CONSTRAINT:AgentJobCancellationRequests:" +
                "CK_AgentJobCancellationRequests_Fingerprint has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupValidator_RejectsMissingOrChangedCancellationReceiptForeignKey(
        bool recreateWithoutCascade)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentJobCancellationRequests
                DROP CONSTRAINT FK_AgentJobCancellationRequests_AgentJobs;
            """ +
            (recreateWithoutCascade
                ? """

                  ALTER TABLE agent.AgentJobCancellationRequests WITH CHECK
                      ADD CONSTRAINT FK_AgentJobCancellationRequests_AgentJobs
                      FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId);
                  ALTER TABLE agent.AgentJobCancellationRequests WITH CHECK
                      CHECK CONSTRAINT FK_AgentJobCancellationRequests_AgentJobs;
                  """
                : string.Empty));

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            recreateWithoutCascade
                ? "FOREIGN_KEY:AgentJobCancellationRequests:" +
                  "FK_AgentJobCancellationRequests_AgentJobs has an incompatible definition or trust state"
                : "missing FOREIGN_KEY:AgentJobCancellationRequests:" +
                  "FK_AgentJobCancellationRequests_AgentJobs",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsCancellationProcedureWithoutReceiptAppendFragment()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "RequestAgentJobCancellation");
        var tampered = procedure.Replace(
            "INSERT agent.AgentJobCancellationRequests",
            "INSERT agent.[AgentJobCancellationRequests]",
            StringComparison.Ordinal);
        Assert.NotEqual(procedure, tampered);
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "PROCEDURE:agent.RequestAgentJobCancellation definition is missing required fragment: " +
                "INSERT agent.AgentJobCancellationRequests",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("job.TenantIdSha256 = @TenantIdSha256", "job.TenantIdSha256 = job.TenantIdSha256")]
    [InlineData("job.PrincipalIdSha256 = @PrincipalIdSha256", "job.PrincipalIdSha256 = job.PrincipalIdSha256")]
    public async Task StartupValidator_RejectsCancellationProcedureOwnerPredicateDrift(
        string requiredPredicate,
        string replacement)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "RequestAgentJobCancellation");
        var tampered = procedure.Replace(requiredPredicate, replacement, StringComparison.Ordinal);
        Assert.NotEqual(procedure, tampered);
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "PROCEDURE:agent.RequestAgentJobCancellation definition is missing required fragment: " +
                requiredPredicate,
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsMissingCancellationAcknowledgementProcedure()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            "DROP PROCEDURE agent.AssertAgentJobCancellationAcknowledgement;");

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "missing PROCEDURE:agent.AssertAgentJobCancellationAcknowledgement",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsCancellationAcknowledgementWithoutReceiptLock()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "AssertAgentJobCancellationAcknowledgement");
        var tampered = procedure.Replace(
            "AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)",
            "[AgentJobCancellationRequests] WITH (UPDLOCK, HOLDLOCK)",
            StringComparison.Ordinal);
        Assert.NotEqual(procedure, tampered);
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "PROCEDURE:agent.AssertAgentJobCancellationAcknowledgement definition is missing required fragment: " +
                "AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(
        "RequestAgentJobCancellation",
        "@ResultAccepted AS Accepted",
        "@ResultAccepted AS WasAccepted")]
    [InlineData(
        "AssertAgentJobCancellationAcknowledgement",
        "SELECT CAST(0 AS bit) AS CanAcknowledge",
        "SELECT CAST(0 AS bit) AS CanProcess")]
    [InlineData(
        "SuspendAgentJobForCommandApproval",
        "@ApprovalId AS ApprovalId",
        "@ApprovalId AS ReturnedApprovalId")]
    public async Task StartupValidator_RejectsMutationResponseProtocolAliasDrift(
        string procedureName,
        string requiredFragment,
        string replacement)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, procedureName);
        var tampered = procedure.Replace(requiredFragment, replacement, StringComparison.Ordinal);
        Assert.NotEqual(procedure, tampered);
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"PROCEDURE:agent.{procedureName} definition is missing required fragment: {requiredFragment}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsMissingCommandApprovalResolverProcedure()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(connectionString, "DROP PROCEDURE agent.ResolveAgentCommandApproval;");

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "missing PROCEDURE:agent.ResolveAgentCommandApproval",
            exception.Message,
            StringComparison.Ordinal);
    }
    [SqlServerConfiguredTheory]
    [InlineData("ProjectScopeSchemaVersion")]
    [InlineData("ProjectScopeSha256")]
    [InlineData("DecisionAuthorizationSha256")]
    public async Task StartupValidator_RejectsMissingCommandApprovalOperatorScopeColumn(string column)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var mutation = column switch
        {
            "ProjectScopeSchemaVersion" => """
                ALTER TABLE agent.AgentCommandApprovalRequests
                    DROP CONSTRAINT CK_AgentCommandApprovalRequests_SchemaVersions;
                ALTER TABLE agent.AgentCommandApprovalRequests
                    DROP CONSTRAINT CK_AgentCommandApprovalRequests_OperatorScope;
                ALTER TABLE agent.AgentCommandApprovalRequests
                    DROP COLUMN ProjectScopeSchemaVersion;
                """,
            "ProjectScopeSha256" => """
                ALTER TABLE agent.AgentCommandApprovalRequests
                    DROP CONSTRAINT CK_AgentCommandApprovalRequests_OperatorScope;
                DROP INDEX IX_AgentCommandApprovalRequests_OperatorPending
                    ON agent.AgentCommandApprovalRequests;
                ALTER TABLE agent.AgentCommandApprovalRequests
                    DROP COLUMN ProjectScopeSha256;
                """,
            "DecisionAuthorizationSha256" => """
                ALTER TABLE agent.AgentCommandApprovalRequests
                    DROP CONSTRAINT CK_AgentCommandApprovalRequests_OperatorScope;
                ALTER TABLE agent.AgentCommandApprovalRequests
                    DROP CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle;
                ALTER TABLE agent.AgentCommandApprovalRequests
                    DROP COLUMN DecisionAuthorizationSha256;
                """,
            _ => throw new InvalidOperationException($"Unsupported mutation column: {column}")
        };
        await ExecuteAsync(connectionString, mutation);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"missing agent.AgentCommandApprovalRequests.{column}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsCommandApprovalOperatorScopePredicateDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentCommandApprovalRequests
                DROP CONSTRAINT CK_AgentCommandApprovalRequests_OperatorScope;
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK ADD
                CONSTRAINT CK_AgentCommandApprovalRequests_OperatorScope
                CHECK (ProjectScopeSchemaVersion = 1);
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
                CK_AgentCommandApprovalRequests_OperatorScope;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "CHECK_CONSTRAINT:AgentCommandApprovalRequests:" +
                "CK_AgentCommandApprovalRequests_OperatorScope has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsCommandApprovalLifecycleWithoutAuthorizationEvidence()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentCommandApprovalRequests
                DROP CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle;
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK ADD
                CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle
                CHECK (Status >= 0 AND Status <= 5);
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
                CK_AgentCommandApprovalRequests_Lifecycle;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "CHECK_CONSTRAINT:AgentCommandApprovalRequests:" +
                "CK_AgentCommandApprovalRequests_Lifecycle has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsUnscopedCommandApprovalOperatorPendingIndex()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            DROP INDEX IX_AgentCommandApprovalRequests_OperatorPending
                ON agent.AgentCommandApprovalRequests;
            CREATE INDEX IX_AgentCommandApprovalRequests_OperatorPending
                ON agent.AgentCommandApprovalRequests(Status, RequestedAt, ApprovalId)
                INCLUDE
                (
                    JobId, RunId, RunAttemptId, NodeExecutionId, OperationId,
                    RequestReasonCode, ExpiresAt, UpdatedAt
                );
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "INDEX:AgentCommandApprovalRequests:" +
                "IX_AgentCommandApprovalRequests_OperatorPending has an incompatible definition",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsMissingOperatorCredentialRevocationLedger()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            "DROP TABLE agent.AgentCommandApprovalOperatorCredentialRevocations;");

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "missing TABLE:agent.AgentCommandApprovalOperatorCredentialRevocations",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsMissingOperatorCredentialRevocationColumn()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                DROP CONSTRAINT CK_AgentCommandApprovalOperatorCredentialRevocations_ReasonCode;
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                DROP COLUMN ReasonCode;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "missing agent.AgentCommandApprovalOperatorCredentialRevocations.ReasonCode",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsOperatorCredentialRevocationTimestampScaleDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                ALTER COLUMN RevokedAtUtc datetime2(6) NOT NULL;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "agent.AgentCommandApprovalOperatorCredentialRevocations.RevokedAtUtc expected " +
            "datetime2(7) NOT NULL",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsMissingAndDisabledOperatorCredentialRevocationUniqueIndex()
    {
        database.RequireAvailable();
        var missingConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            missingConnection,
            """
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                DROP CONSTRAINT UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256;
            """);
        var missing = await AssertSchemaRejectedAsync(missingConnection);
        Assert.Contains(
            "missing INDEX:AgentCommandApprovalOperatorCredentialRevocations:" +
            "UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256",
            missing.Message,
            StringComparison.Ordinal);

        var disabledConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            disabledConnection,
            """
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                DROP CONSTRAINT UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256;
            CREATE UNIQUE INDEX UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256
                ON agent.AgentCommandApprovalOperatorCredentialRevocations(CredentialIdSha256);
            ALTER INDEX UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256
                ON agent.AgentCommandApprovalOperatorCredentialRevocations DISABLE;
            """);
        var disabled = await AssertSchemaRejectedAsync(disabledConnection);
        Assert.Contains(
            "INDEX:AgentCommandApprovalOperatorCredentialRevocations:" +
            "UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256 " +
            "has an incompatible definition",
            disabled.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsDisabledUntrustedAndAlteredOperatorCredentialRevocationCheck()
    {
        database.RequireAvailable();
        const string constraint =
            "CK_AgentCommandApprovalOperatorCredentialRevocations_ReasonCode";

        var disabledConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            disabledConnection,
            $"""
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                NOCHECK CONSTRAINT {constraint};
            """);
        var disabled = await AssertSchemaRejectedAsync(disabledConnection);
        Assert.Contains(
            $"CHECK_CONSTRAINT:AgentCommandApprovalOperatorCredentialRevocations:{constraint} " +
            "has an incompatible definition or trust state",
            disabled.Message,
            StringComparison.Ordinal);

        var untrustedConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            untrustedConnection,
            $"""
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                NOCHECK CONSTRAINT {constraint};
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                CHECK CONSTRAINT {constraint};
            """);
        var untrusted = await AssertSchemaRejectedAsync(untrustedConnection);
        Assert.Contains(
            $"CHECK_CONSTRAINT:AgentCommandApprovalOperatorCredentialRevocations:{constraint} " +
            "has an incompatible definition or trust state",
            untrusted.Message,
            StringComparison.Ordinal);

        var alteredConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            alteredConnection,
            $"""
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                DROP CONSTRAINT {constraint};
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations WITH CHECK ADD
                CONSTRAINT {constraint}
                CHECK (DATALENGTH(ReasonCode) BETWEEN 1 AND 127);
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations WITH CHECK
                CHECK CONSTRAINT {constraint};
            """);
        var altered = await AssertSchemaRejectedAsync(alteredConnection);
        Assert.Contains(
            $"CHECK_CONSTRAINT:AgentCommandApprovalOperatorCredentialRevocations:{constraint} " +
            "has an incompatible definition or trust state",
            altered.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultNormalization_AllReviewedSpecificationsUseTheActualMetadataCanonicalForm()
    {
        var defaults = GetStaticValues(GetValidatorType(), "RequiredDefaults").ToArray();
        Assert.NotEmpty(defaults);
        foreach (var specification in defaults)
        {
            var expected = GetProperty<string>(specification, "NormalizedDefinition");
            Assert.Equal(NormalizePredicate(expected), expected);
        }
    }

    [Theory]
    [InlineData("SYSUTCDATETIME()")]
    [InlineData("(sysutcdatetime())")]
    [InlineData(" ( ( SYSUTCDATETIME ( ) ) ) ")]
    [InlineData("\r\n(SYSUTCDATETIME())\r\n")]
    public void DefaultNormalization_ReviewedClockMetadataMatchesSpecification(string definition)
    {
        Assert.Equal(
            GetProperty<string>(GetCredentialRevocationDefaultSpecification(), "NormalizedDefinition"),
            NormalizePredicate(definition));
    }

    [Theory]
    [InlineData("(GETUTCDATE())")]
    [InlineData("(GETDATE())")]
    [InlineData("(SYSDATETIME())")]
    [InlineData("(SYSDATETIMEOFFSET())")]
    [InlineData("(CURRENT_TIMESTAMP)")]
    [InlineData("(DATEADD(SECOND, 1, SYSUTCDATETIME()))")]
    public void DefaultNormalization_DifferentClockDefinitionsRemainRejected(string definition)
    {
        Assert.NotEqual(
            GetProperty<string>(GetCredentialRevocationDefaultSpecification(), "NormalizedDefinition"),
            NormalizePredicate(definition));
    }

    [Fact]
    public void DefaultNormalization_ReviewedSchemaClockExpressionMatchesSpecification()
    {
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var matches = Regex.Matches(schema,
            @"CONSTRAINT\s+DF_AgentCommandApprovalOperatorCredentialRevocations_RevokedAtUtc\s+DEFAULT\s+(?<expression>[^,\r\n]+),");
        var match = Assert.Single(matches.Cast<Match>());
        var expression = match.Groups["expression"].Value.Trim();
        Assert.Equal("SYSUTCDATETIME()", expression);
        var specification = GetCredentialRevocationDefaultSpecification();
        Assert.Equal("RevokedAtUtc", GetProperty<string>(specification, "Column"));
        Assert.Equal("DF_AgentCommandApprovalOperatorCredentialRevocations_RevokedAtUtc",
            GetProperty<string>(specification, "Name"));
        Assert.Equal(GetProperty<string>(specification, "NormalizedDefinition"), NormalizePredicate(expression));
    }

    [SqlServerConfiguredFact]
    public async Task DefaultNormalization_ActualReviewedSqlMetadataPassesProductionDefaultValidation()
    {
        database.RequireAvailable();
        await using var connection = new SqlConnection(await CreateSchemaDatabaseAsync());
        await connection.OpenAsync();
        var errors = new List<string>();
        var validateDefaults = GetValidatorType().GetMethod(
            "ValidateDefaultsAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(validateDefaults);
        await Assert.IsAssignableFrom<Task>(validateDefaults.Invoke(null, [connection, errors, CancellationToken.None]));
        Assert.Empty(errors);
    }

    private static object GetCredentialRevocationDefaultSpecification() =>
        Assert.Single(GetStaticValues(GetValidatorType(), "RequiredDefaults"), value =>
            GetProperty<string>(value, "Table") == "AgentCommandApprovalOperatorCredentialRevocations");

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsMissingAndAlteredOperatorCredentialRevocationDefault()
    {
        database.RequireAvailable();
        const string constraint =
            "DF_AgentCommandApprovalOperatorCredentialRevocations_RevokedAtUtc";

        var missingConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            missingConnection,
            $"""
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                DROP CONSTRAINT {constraint};
            """);
        var missing = await AssertSchemaRejectedAsync(missingConnection);
        Assert.Contains(
            $"missing DEFAULT_CONSTRAINT:AgentCommandApprovalOperatorCredentialRevocations:{constraint}",
            missing.Message,
            StringComparison.Ordinal);

        var alteredConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            alteredConnection,
            $"""
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations
                DROP CONSTRAINT {constraint};
            ALTER TABLE agent.AgentCommandApprovalOperatorCredentialRevocations ADD
                CONSTRAINT {constraint} DEFAULT GETUTCDATE() FOR RevokedAtUtc;
            """);
        var altered = await AssertSchemaRejectedAsync(alteredConnection);
        Assert.Contains(
            $"DEFAULT_CONSTRAINT:AgentCommandApprovalOperatorCredentialRevocations:{constraint} " +
            "has an incompatible column or definition",
            altered.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData(
        "CreateAgentCommandApprovalRequest",
        "ProjectScopeSchemaVersion, ProjectScopeSha256",
        "[ProjectScopeSchemaVersion], ProjectScopeSha256")]
    [InlineData(
        "SuspendAgentJobForCommandApproval",
        "approval.ProjectScopeSha256 = @ProjectScopeSha256",
        "approval.ProjectScopeSha256 = approval.ProjectScopeSha256")]
    [InlineData(
        "DecideAgentCommandApprovalRequest",
        "DecisionAuthorizationSha256 = @DecisionAuthorizationSha256",
        "DecisionAuthorizationSha256 = DecisionAuthorizationSha256")]
    [InlineData(
        "DecideAgentCommandApprovalAndRequeueJob",
        "@AuthorizationContractVersion <> 1",
        "@AuthorizationContractVersion < 0")]
    [InlineData(
        "DecideAgentCommandApprovalAndRequeueJob",
        "@DecisionStatus = 1 AND @AuthorizationRole <> 3",
        "@DecisionStatus = 1 AND @AuthorizationRole NOT IN (1, 3)")]
    [InlineData(
        "DecideAgentCommandApprovalAndRequeueJob",
        "'command-approval-operator-authorization/v1'",
        "'command-approval-operator-authorization/v0'")]
    [InlineData(
        "ListPendingAgentCommandApprovalsForOperator",
        "approval.ProjectScopeSha256 = @ProjectScopeSha256",
        "approval.ProjectScopeSha256 = approval.ProjectScopeSha256")]
    [InlineData(
        "GetAgentCommandApprovalOperatorCredentialRevocations",
        "WITH (HOLDLOCK)",
        "WITH (NOLOCK)")]
    [InlineData(
        "RevokeAgentCommandApprovalOperatorCredential",
        "WITH (UPDLOCK, HOLDLOCK)",
        "WITH (UPDLOCK)")]
    [InlineData(
        "GetAgentCommandApprovalForOperator",
        "approval.ProjectScopeSha256 = @ProjectScopeSha256",
        "approval.ProjectScopeSha256 = approval.ProjectScopeSha256")]
    public async Task StartupValidator_RejectsCommandApprovalOperatorProcedureContractMutation(
        string procedureName,
        string requiredFragment,
        string replacement)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, procedureName);
        var tampered = procedure.Replace(requiredFragment, replacement, StringComparison.Ordinal);
        Assert.NotEqual(procedure, tampered);
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"PROCEDURE:agent.{procedureName} definition is missing required fragment: {requiredFragment}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData("FK_AgentCommandApprovalRequests_RunScope")]
    [InlineData("FK_AgentCommandApprovalRequests_NodeScope")]
    [InlineData("FK_AgentCommandApprovalRequests_OperationScope")]
    public async Task StartupValidator_RejectsMissingCommandApprovalCompositeScope(string constraintName)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            $"ALTER TABLE agent.AgentCommandApprovalRequests DROP CONSTRAINT {constraintName};");

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            $"missing FOREIGN_KEY:AgentCommandApprovalRequests:{constraintName}",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsNotForReplicationCommandApprovalLifecycleCheck()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var predicate = await ScalarAsync<string>(
            connectionString,
            """
            SELECT definition
            FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
              AND name = N'CK_AgentCommandApprovalRequests_Lifecycle';
            """);
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.AgentCommandApprovalRequests
                DROP CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle;
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
                ADD CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle
                CHECK NOT FOR REPLICATION ({predicate});
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
                CK_AgentCommandApprovalRequests_Lifecycle;
            """);

        Assert.Equal(
            1,
            await ScalarAsync<int>(
                connectionString,
                """
                SELECT CONVERT(int, is_not_for_replication)
                FROM sys.check_constraints
                WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
                  AND name = N'CK_AgentCommandApprovalRequests_Lifecycle';
                """));

        var exception = await AssertSchemaRejectedAsync(connectionString);
        Assert.Contains(
            "CHECK_CONSTRAINT:AgentCommandApprovalRequests:" +
                "CK_AgentCommandApprovalRequests_Lifecycle has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsNotForReplicationCommandApprovalScopeForeignKey()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentCommandApprovalRequests
                DROP CONSTRAINT FK_AgentCommandApprovalRequests_OperationScope;
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK
                ADD CONSTRAINT FK_AgentCommandApprovalRequests_OperationScope
                FOREIGN KEY (OperationId, NodeExecutionId)
                REFERENCES agent.AgentActionOperations(OperationId, NodeExecutionId)
                NOT FOR REPLICATION;
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
                FK_AgentCommandApprovalRequests_OperationScope;
            """);

        Assert.Equal(
            1,
            await ScalarAsync<int>(
                connectionString,
                """
                SELECT CONVERT(int, is_not_for_replication)
                FROM sys.foreign_keys
                WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
                  AND name = N'FK_AgentCommandApprovalRequests_OperationScope';
                """));

        var exception = await AssertSchemaRejectedAsync(connectionString);
        Assert.Contains(
            "FOREIGN_KEY:AgentCommandApprovalRequests:" +
                "FK_AgentCommandApprovalRequests_OperationScope has an incompatible definition or trust state",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredTheory]
    [InlineData((byte)3)]
    [InlineData((byte)4)]
    public async Task CommandApprovalLifecycle_RejectsNullRequiredTerminalEvidence(byte status)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();

        var exception = await Assert.ThrowsAsync<SqlException>(
            () => ExecuteAsync(connectionString, CreateInvalidApprovalLifecycleInsert(status)));

        Assert.Equal(547, exception.Number);
        Assert.Contains("CK_AgentCommandApprovalRequests_Lifecycle", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task CommandApprovalCreate_RejectsWrongBindingDuplicateAndOverlongDigestPrefixes()
    {
        database.RequireAvailable();
        var operation = await CreateApprovalOperationAsync(await CreateSchemaDatabaseAsync(), "approval-create");

        await AssertSqlExceptionNumberAsync(
            51201,
            () => CreateApprovalAsync(operation, fencingToken: operation.Lease.FencingToken + 1));
        await AssertSqlExceptionNumberAsync(
            51201,
            () => CreateApprovalAsync(operation, nodeExecutionId: Guid.NewGuid()));
        Assert.Equal(0, await CountApprovalsAsync(operation.ConnectionString, operation.Definition.OperationId));

        foreach (var parameterName in new[]
        {
            "CommandFingerprintSha256", "WorkspaceFingerprintSha256", "HardPolicySha256",
            "AuthorizationPolicySha256", "ExecutionEnvironmentSha256", "TargetEnvironmentSha256",
            "ToolArtifactSha256", "OperationInputHash", "ActorSha256",
            "IdempotencyKeySha256", "TicketSha256"
        })
        {
            await AssertSqlExceptionNumberAsync(
                51200,
                () => CreateApprovalAsync(
                    operation,
                    digestOverrides: new Dictionary<string, string?>
                    {
                        [parameterName] = new string('a', 64) + "0"
                    }));
            Assert.Equal(0, await CountApprovalsAsync(operation.ConnectionString, operation.Definition.OperationId));
        }

        var created = await CreateApprovalAsync(operation);
        Assert.Equal((byte)0, created.Status);
        Assert.False(created.IdempotentReplay);
        Assert.Equal(1, await CountApprovalEventsAsync(operation.ConnectionString, created.ApprovalId));
        Assert.Equal(1, await ScalarAsync<int>(
            operation.ConnectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentCommandApprovalEvents
            WHERE ApprovalId = @ApprovalId
              AND ApprovalSequence = 1
              AND EventType = N'Created'
              AND JobId = @JobId
              AND RunId = @RunId
              AND RunAttemptId = @RunAttemptId
              AND NodeExecutionId = @NodeExecutionId
              AND OperationId = @OperationId;
            """,
            ApprovalScopeParameters(operation, created.ApprovalId)));

        await AssertSqlExceptionNumberAsync(
            51202,
            () => CreateApprovalAsync(operation, approvalId: Guid.NewGuid()));
        Assert.Equal(1, await CountApprovalsAsync(operation.ConnectionString, operation.Definition.OperationId));
    }

    [SqlServerConfiguredFact]
    public async Task CommandApprovalDecision_IsConcurrentCasAndIdempotentButConflictsFailClosed()
    {
        database.RequireAvailable();
        var context = await CreateApprovalContextAsync(await CreateSchemaDatabaseAsync());
        var operation = await PrepareApprovalOperationAsync(context, "approval-decision-race");
        var created = await CreateApprovalAsync(operation);

        var grant = CaptureSqlOutcomeAsync(() => DecideApprovalAsync(
            operation,
            created,
            decisionStatus: 1,
            reasonCode: "approval.granted",
            actorHash: new string('1', 64),
            idempotencyHash: new string('2', 64),
            ticketHash: new string('3', 64)));
        var deny = CaptureSqlOutcomeAsync(() => DecideApprovalAsync(
            operation,
            created,
            decisionStatus: 2,
            reasonCode: "approval.denied",
            actorHash: new string('4', 64),
            idempotencyHash: new string('5', 64),
            ticketHash: new string('6', 64)));

        var outcomes = await Task.WhenAll(grant, deny);
        var winner = Assert.Single(outcomes, outcome => outcome.Result is not null).Result!;
        var loser = Assert.Single(outcomes, outcome => outcome.Exception is not null).Exception!;
        Assert.Equal(51212, loser.Number);
        Assert.Contains(winner.Status, new byte[] { 1, 2 });
        Assert.Equal(2, await CountApprovalEventsAsync(operation.ConnectionString, created.ApprovalId));

        var winnerReason = winner.Status == 1 ? "approval.granted" : "approval.denied";
        var winnerActor = winner.Status == 1 ? new string('1', 64) : new string('4', 64);
        var winnerIdempotency = winner.Status == 1 ? new string('2', 64) : new string('5', 64);
        var winnerTicket = winner.Status == 1 ? new string('3', 64) : new string('6', 64);
        var replay = await DecideApprovalAsync(
            operation,
            created,
            winner.Status,
            winnerReason,
            winnerActor,
            winnerIdempotency,
            winnerTicket);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(2, await CountApprovalEventsAsync(operation.ConnectionString, created.ApprovalId));

        await AssertSqlExceptionNumberAsync(
            51212,
            () => DecideApprovalAsync(
                operation,
                created,
                winner.Status == 1 ? (byte)2 : (byte)1,
                winner.Status == 1 ? "approval.denied" : "approval.granted",
                new string('7', 64),
                new string('8', 64),
                new string('9', 64)));

        var secondOperation = await PrepareApprovalOperationAsync(context, "approval-opposite-decision");
        var secondCreated = await CreateApprovalAsync(secondOperation);
        var oppositeStatus = winner.Status == 1 ? (byte)2 : (byte)1;
        var opposite = await DecideApprovalAsync(
            secondOperation,
            secondCreated,
            oppositeStatus,
            oppositeStatus == 1 ? "approval.granted" : "approval.denied",
            new string('a', 64),
            new string('b', 64),
            new string('c', 64));
        Assert.Equal(oppositeStatus, opposite.Status);
        Assert.Equal(1, await ScalarAsync<int>(
            operation.ConnectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentCommandApprovalEvents
            WHERE ApprovalId = @ApprovalId
              AND ApprovalSequence = 2
              AND EventType = @EventType
              AND FromStatus = 0
              AND ToStatus = @ToStatus;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = secondCreated.ApprovalId },
            new SqlParameter("@EventType", SqlDbType.NVarChar, 64)
            {
                Value = oppositeStatus == 1 ? "Granted" : "Denied"
            },
            new SqlParameter("@ToStatus", SqlDbType.TinyInt) { Value = oppositeStatus }));
    }

    [SqlServerConfiguredFact]
    public async Task CommandApprovalExpiryAndConsume_UseOneStrictSqlTimeBoundary()
    {
        database.RequireAvailable();
        var context = await CreateApprovalContextAsync(await CreateSchemaDatabaseAsync());
        var pendingOperation = await PrepareApprovalOperationAsync(context, "approval-expiry-boundary");
        var pending = await CreateApprovalAsync(
            pendingOperation,
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(5));

        await AssertSqlExceptionNumberAsync(51223, () => ExpireApprovalAsync(pendingOperation, pending));
        await ExecuteAsync(
            pendingOperation.ConnectionString,
            """
            UPDATE agent.AgentCommandApprovalRequests
            SET ExpiresAt = SYSUTCDATETIME()
            WHERE ApprovalId = @ApprovalId;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = pending.ApprovalId });
        var expired = await ExpireApprovalAsync(pendingOperation, pending);
        Assert.Equal((byte)3, expired.Status);
        Assert.Equal(1, await ScalarAsync<int>(
            pendingOperation.ConnectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentCommandApprovalEvents
            WHERE ApprovalId = @ApprovalId
              AND ApprovalSequence = 2
              AND EventType = N'Expired'
              AND ReasonCode = N'approval.expired';
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = pending.ApprovalId }));

        var grantedOperation = await PrepareApprovalOperationAsync(context, "approval-consume-boundary");
        var grantedPending = await CreateApprovalAsync(
            grantedOperation,
            expiresAt: DateTimeOffset.UtcNow.AddMinutes(5));
        var granted = await DecideApprovalAsync(
            grantedOperation,
            grantedPending,
            1,
            "approval.granted",
            new string('d', 64),
            new string('e', 64),
            new string('f', 64));
        await ExecuteAsync(
            grantedOperation.ConnectionString,
            """
            UPDATE agent.AgentCommandApprovalRequests
            SET ExpiresAt = SYSUTCDATETIME()
            WHERE ApprovalId = @ApprovalId;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = granted.ApprovalId });
        await AssertSqlExceptionNumberAsync(
            51234,
            () => ConsumeApprovalAsync(grantedOperation, granted, grantedOperation.Lease.WorkerVersion));
        Assert.Equal(1, await ScalarAsync<int>(
            grantedOperation.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = granted.ApprovalId }));
        Assert.Equal(2, await CountApprovalEventsAsync(grantedOperation.ConnectionString, granted.ApprovalId));
    }

    [SqlServerConfiguredFact]
    public async Task RuntimeDispatchProcedures_BypassDirectTableDeniesAndAllowCompatibleMixedVersionTakeover()
    {
        database.RequireAvailable();
        var context = await CreateApprovalContextAsync(await CreateSchemaDatabaseAsync());
        var approvedOperation = await PrepareApprovalOperationAsync(context, "approval-runtime-consume");
        var noApprovalOperation = await PrepareApprovalOperationAsync(context, "approval-runtime-none");
        var created = await CreateApprovalAsync(approvedOperation);
        var granted = await DecideApprovalAsync(
            approvedOperation,
            created,
            1,
            "approval.granted",
            new string('1', 64),
            new string('2', 64),
            new string('3', 64));

        const string takeoverOwner = "command-worker-takeover";
        const long takeoverFence = 2;
        const string takeoverWorkerVersion = "worker/v2-compatible";
        await TakeOverLeaseAsync(context, takeoverOwner, takeoverFence);
        Assert.Equal("worker/v1", await ScalarAsync<string>(
            context.ConnectionString,
            "SELECT WorkerVersion FROM agent.AgentActionOperations WHERE OperationId = @OperationId;",
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
            {
                Value = approvedOperation.Definition.OperationId
            }));

        await ExecuteAsync(
            context.ConnectionString,
            """
            CREATE USER command_approval_runtime_test WITHOUT LOGIN;
            ALTER ROLE coding_agent_runtime ADD MEMBER command_approval_runtime_test;
            """);
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            context.ConnectionString,
            "command_approval_runtime_test",
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalRequests;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            context.ConnectionString,
            "command_approval_runtime_test",
            "UPDATE agent.AgentCommandApprovalRequests SET UpdatedAt = UpdatedAt WHERE ApprovalId = NEWID();"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            context.ConnectionString,
            "command_approval_runtime_test",
            """
            INSERT agent.AgentCommandApprovalEvents
                (ApprovalId, ApprovalSequence, JobId, RunId, RunAttemptId, NodeExecutionId,
                 OperationId, EventType, FromStatus, ToStatus, ReasonCode, CreatedAt)
            VALUES
                (NEWID(), 1, NEWID(), NEWID(), NEWID(), NEWID(), NEWID(), N'Created', NULL, 0,
                 N'approval.requested', SYSUTCDATETIME());
            """));

        await using var connection = new SqlConnection(context.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
        await ExecuteOnConnectionAsync(connection, transaction, "EXECUTE AS USER = N'command_approval_runtime_test';");
        try
        {
            var loadedStatus = await LoadApprovalForDispatchAsync(
                connection,
                transaction,
                approvedOperation,
                takeoverOwner,
                takeoverFence);
            Assert.Equal((byte)1, loadedStatus);
            await AssertNoApprovalForDispatchAsync(
                connection,
                transaction,
                noApprovalOperation,
                takeoverOwner,
                takeoverFence);
            var consumed = await ConsumeApprovalOnConnectionAsync(
                connection,
                transaction,
                approvedOperation,
                granted,
                takeoverOwner,
                takeoverFence,
                takeoverWorkerVersion);
            Assert.Equal((byte)4, consumed.Status);
            await ExecuteOnConnectionAsync(connection, transaction, "REVERT;");
            await transaction.CommitAsync();
        }
        catch
        {
            try
            {
                await ExecuteOnConnectionAsync(connection, transaction, "REVERT;");
            }
            catch (SqlException)
            {
            }
            await transaction.RollbackAsync();
            throw;
        }

        Assert.Equal(1, await ScalarAsync<int>(
            context.ConnectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentCommandApprovalEvents
            WHERE ApprovalId = @ApprovalId
              AND ApprovalSequence = 3
              AND EventType = N'Consumed'
              AND FromStatus = 1
              AND ToStatus = 4
              AND ReasonCode = N'approval.consumed'
              AND LeaseOwner = @LeaseOwner
              AND FencingToken = @FencingToken
              AND WorkerVersion = @WorkerVersion
              AND Actor = @Actor
              AND DecisionTicketHash = @Ticket
              AND DecisionIdempotencyKeyHash = @Idempotency
              AND JobId = @JobId
              AND RunId = @RunId
              AND RunAttemptId = @RunAttemptId
              AND NodeExecutionId = @NodeExecutionId
              AND OperationId = @OperationId;
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = granted.ApprovalId },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = takeoverOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = takeoverFence },
            new SqlParameter("@WorkerVersion", SqlDbType.NVarChar, 128) { Value = takeoverWorkerVersion },
            new SqlParameter("@Actor", SqlDbType.NVarChar, 256) { Value = new string('1', 64) },
            new SqlParameter("@Ticket", SqlDbType.Char, 64) { Value = new string('3', 64) },
            new SqlParameter("@Idempotency", SqlDbType.Char, 64) { Value = new string('2', 64) },
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = context.Lease.JobId },
            new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = context.Lease.RunId },
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = context.Lease.RunAttemptId },
            new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier)
            {
                Value = approvedOperation.Definition.NodeExecutionId
            },
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
            {
                Value = approvedOperation.Definition.OperationId
            }));
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsDisabledUntrustedAndNotForReplicationApprovalEventContracts()
    {
        database.RequireAvailable();

        var disabledConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            disabledConnection,
            "ALTER INDEX IX_AgentCommandApprovalEvents_OperationTime ON agent.AgentCommandApprovalEvents DISABLE;");
        var disabled = await AssertSchemaRejectedAsync(disabledConnection);
        Assert.Contains(
            "INDEX:AgentCommandApprovalEvents:IX_AgentCommandApprovalEvents_OperationTime",
            disabled.Message,
            StringComparison.Ordinal);

        var untrustedConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            untrustedConnection,
            "ALTER TABLE agent.AgentCommandApprovalEvents NOCHECK CONSTRAINT CK_AgentCommandApprovalEvents_Lifecycle;");
        var untrusted = await AssertSchemaRejectedAsync(untrustedConnection);
        Assert.Contains(
            "CHECK_CONSTRAINT:AgentCommandApprovalEvents:CK_AgentCommandApprovalEvents_Lifecycle",
            untrusted.Message,
            StringComparison.Ordinal);

        var nfrCheckConnection = await CreateSchemaDatabaseAsync();
        var lifecycle = await ScalarAsync<string>(
            nfrCheckConnection,
            """
            SELECT definition
            FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalEvents')
              AND name = N'CK_AgentCommandApprovalEvents_Lifecycle';
            """);
        await ExecuteAsync(
            nfrCheckConnection,
            "ALTER TABLE agent.AgentCommandApprovalEvents DROP CONSTRAINT CK_AgentCommandApprovalEvents_Lifecycle;\n" +
            "ALTER TABLE agent.AgentCommandApprovalEvents WITH CHECK ADD CONSTRAINT " +
            "CK_AgentCommandApprovalEvents_Lifecycle CHECK NOT FOR REPLICATION (" + lifecycle + ");\n" +
            "ALTER TABLE agent.AgentCommandApprovalEvents WITH CHECK CHECK CONSTRAINT " +
            "CK_AgentCommandApprovalEvents_Lifecycle;");
        var nfrCheck = await AssertSchemaRejectedAsync(nfrCheckConnection);
        Assert.Contains(
            "CHECK_CONSTRAINT:AgentCommandApprovalEvents:CK_AgentCommandApprovalEvents_Lifecycle",
            nfrCheck.Message,
            StringComparison.Ordinal);

        var nfrForeignKeyConnection = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            nfrForeignKeyConnection,
            """
            ALTER TABLE agent.AgentCommandApprovalEvents
                DROP CONSTRAINT FK_AgentCommandApprovalEvents_RequestScope;
            ALTER TABLE agent.AgentCommandApprovalEvents WITH CHECK ADD
                CONSTRAINT FK_AgentCommandApprovalEvents_RequestScope
                FOREIGN KEY
                    (ApprovalId, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId)
                REFERENCES agent.AgentCommandApprovalRequests
                    (ApprovalId, JobId, RunId, RunAttemptId, NodeExecutionId, OperationId)
                NOT FOR REPLICATION;
            ALTER TABLE agent.AgentCommandApprovalEvents WITH CHECK CHECK CONSTRAINT
                FK_AgentCommandApprovalEvents_RequestScope;
            """);
        var nfrForeignKey = await AssertSchemaRejectedAsync(nfrForeignKeyConnection);
        Assert.Contains(
            "FOREIGN_KEY:AgentCommandApprovalEvents:FK_AgentCommandApprovalEvents_RequestScope",
            nfrForeignKey.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task SchemaUpgrade_RebuildsLegacyCommandApprovalLifecycleWithCheck()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentCommandApprovalRequests
                DROP CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle;
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK ADD
                CONSTRAINT CK_AgentCommandApprovalRequests_Lifecycle
                CHECK (Status BETWEEN 0 AND 3);
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
                CK_AgentCommandApprovalRequests_Lifecycle;
            """);

        await database.ApplySchemaAsync(connectionString);

        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
              AND name = N'CK_AgentCommandApprovalRequests_Lifecycle'
              AND is_disabled = 0
              AND is_not_trusted = 0
              AND is_not_for_replication = 0;
            """));
        var definition = await ScalarAsync<string>(
            connectionString,
            """
            SELECT definition
            FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentCommandApprovalRequests')
              AND name = N'CK_AgentCommandApprovalRequests_Lifecycle';
            """);
        Assert.Contains("status=4", NormalizePredicate(definition), StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredProcedureDefinitionContracts_CoverEveryRequiredProcedure()
    {
        var validatorType = GetValidatorType();
        var proceduresField = validatorType.GetField(
            "RequiredProcedures",
            BindingFlags.NonPublic | BindingFlags.Static);
        var fragmentsField = validatorType.GetField(
            "RequiredProcedureDefinitionFragments",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(proceduresField);
        Assert.NotNull(fragmentsField);
        var procedures = Assert.IsType<string[]>(proceduresField.GetValue(null));
        var fragments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(
            fragmentsField.GetValue(null));

        Assert.Equal(
            procedures.Order(StringComparer.OrdinalIgnoreCase),
            fragments.Keys.Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(procedures, procedure => Assert.NotEmpty(fragments[procedure]));
        Assert.Contains("ExpireAgentCommandApprovalRequest", fragments.Keys);
        Assert.Contains("ResolveAgentCommandApproval", fragments.Keys);
        Assert.Contains("LoadAgentCommandApprovalForDispatch", fragments.Keys);
        Assert.Contains("AssertNoAgentCommandApprovalForDispatch", fragments.Keys);
        Assert.Contains("ConsumeAgentCommandApprovalForDispatch", fragments.Keys);
    }

    [Fact]
    public void RequiredProcedureDefinitionContracts_MatchSchemaScript()
    {
        var validatorType = GetValidatorType();
        var proceduresField = validatorType.GetField(
            "RequiredProcedures",
            BindingFlags.NonPublic | BindingFlags.Static);
        var fragmentsField = validatorType.GetField(
            "RequiredProcedureDefinitionFragments",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(proceduresField);
        Assert.NotNull(fragmentsField);
        var procedures = Assert.IsType<string[]>(proceduresField.GetValue(null));
        var contracts = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(
            fragmentsField.GetValue(null));
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());

        foreach (var procedure in procedures)
        {
            var normalizedDefinition = NormalizeSqlModuleDefinition(ExtractProcedure(schema, procedure));
            foreach (var fragment in contracts[procedure])
            {
                Assert.True(
                    InvokeSqlModulePredicate(
                        "ContainsNormalizedSqlFragment",
                        normalizedDefinition,
                        NormalizeSqlModuleDefinition(fragment)),
                    $"Procedure agent.{procedure} is missing reviewed fragment: {fragment}");
            }
        }
    }

    [Fact]
    public void SqlModuleSecurityDetection_IsCommentAndTokenBoundarySafe()
    {
        Assert.True(InvokeSqlModulePredicate(
            "ContainsDynamicSql",
            NormalizeSqlModuleDefinition("DECLARE @sql nvarchar(max); EXEC/**/(@sql);")));
        Assert.True(InvokeSqlModulePredicate(
            "ContainsDynamicSql",
            NormalizeSqlModuleDefinition("EXEC [sys].[sp_executesql] @sql;")));
        Assert.False(InvokeSqlModulePredicate(
            "ContainsDynamicSql",
            NormalizeSqlModuleDefinition("EXEC agent.StaticProcedure @Value = 1;")));
        Assert.True(InvokeSqlModulePredicate(
            "ContainsExecuteAs",
            NormalizeSqlModuleDefinition("WITH EXECUTE/**/AS OWNER")));
        Assert.True(InvokeSqlModulePredicate(
            "ContainsNormalizedSqlFragment",
            NormalizeSqlModuleDefinition("SELECT Payload FROM agent.Sample;"),
            NormalizeSqlModuleDefinition("Payload")));
        Assert.False(InvokeSqlModulePredicate(
            "ContainsNormalizedSqlFragment",
            NormalizeSqlModuleDefinition("SELECT PayloadHash FROM agent.Sample;"),
            NormalizeSqlModuleDefinition("Payload")));
        Assert.False(InvokeSqlModulePredicate(
            "ContainsNormalizedSqlFragment",
            NormalizeSqlModuleDefinition("SELECT 1; /* Payload */"),
            NormalizeSqlModuleDefinition("Payload")));
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsNoOpAssertNoApprovalForDispatchProcedure()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var validatorType = GetValidatorType();
        var fragmentsField = validatorType.GetField(
            "RequiredProcedureDefinitionFragments",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(fragmentsField);
        var contracts = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(
            fragmentsField.GetValue(null));
        var commentedFragments = string.Join(
            "\n    ",
            contracts["AssertNoAgentCommandApprovalForDispatch"].Select(fragment => $"-- {fragment}"));
        await ExecuteAsync(
            connectionString,
            $"""
            CREATE OR ALTER PROCEDURE agent.AssertNoAgentCommandApprovalForDispatch
                @JobId uniqueidentifier,
                @RunId uniqueidentifier,
                @RunAttemptId uniqueidentifier,
                @NodeExecutionId uniqueidentifier,
                @OperationId uniqueidentifier,
                @LeaseOwner nvarchar(400),
                @FencingToken bigint
            AS
            BEGIN
                SET NOCOUNT ON;
                RETURN;
                {commentedFragments}
            END;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "PROCEDURE:agent.AssertNoAgentCommandApprovalForDispatch definition is missing required fragment",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsProcedureWithExecuteAsOwner()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "AssertNoAgentCommandApprovalForDispatch");
        var tampered = procedure.Replace(
            "\nAS\nBEGIN",
            "\nWITH EXECUTE AS OWNER\nAS\nBEGIN",
            StringComparison.Ordinal);
        Assert.NotEqual(procedure, tampered);
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "PROCEDURE:agent.AssertNoAgentCommandApprovalForDispatch must execute as CALLER",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsCommentSplitDynamicSql()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var procedure = ExtractProcedure(schema, "AssertNoAgentCommandApprovalForDispatch");
        var end = procedure.LastIndexOf("\nEND;", StringComparison.Ordinal);
        Assert.True(end > 0);
        var tampered = procedure.Insert(
            end,
            "\n    DECLARE @sql nvarchar(max) = N'SELECT 1';\n    EXEC/**/(@sql);\n");
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "PROCEDURE:agent.AssertNoAgentCommandApprovalForDispatch must not use dynamic SQL",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsDeadlineTriggerWithAdditionalInsertEvent()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var trigger = ExtractTrigger(schema, "TR_AgentRunAttempts_EnforceLlmDispatchDeadline");
        var tampered = trigger.Replace(
            "AFTER UPDATE",
            "AFTER UPDATE, INSERT",
            StringComparison.Ordinal);
        Assert.NotEqual(trigger, tampered);
        await ExecuteAsync(connectionString, tampered);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "TRIGGER:agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline has an incompatible event set",
            exception.Message,
            StringComparison.Ordinal);
        Assert.Contains("expected [UPDATE]", exception.Message, StringComparison.Ordinal);
        Assert.Contains("actual [INSERT, UPDATE]", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewedLlmDispatchDeadlineTriggerDefinition_MatchesSchemaScript()
    {
        var trigger = Assert.Single(
            GetStaticValues(GetValidatorType(), "RequiredTriggers"),
            value => GetProperty<string>(value, "Name") ==
                "TR_AgentRunAttempts_EnforceLlmDispatchDeadline");
        Assert.Equal("AgentRunAttempts", GetProperty<string>(trigger, "Table"));
        Assert.Equal(
            "TR_AgentRunAttempts_EnforceLlmDispatchDeadline",
            GetProperty<string>(trigger, "Name"));
        Assert.Equal(["UPDATE"], GetProperty<string[]>(trigger, "RequiredEvents"));

        var reviewed = GetProperty<string>(trigger, "ReviewedDefinition");
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var deployed = ExtractTrigger(schema, "TR_AgentRunAttempts_EnforceLlmDispatchDeadline");

        Assert.Equal(
            NormalizeSqlModuleDefinition(reviewed),
            NormalizeSqlModuleDefinition(deployed));
    }

    [Fact]
    public void ReviewedLlmTokenReservationRecoveryTriggerDefinitions_MatchSchemaScript()
    {
        var triggers = GetStaticValues(GetValidatorType(), "RequiredTriggers")
            .Where(value => GetProperty<string>(value, "Name") is
                "TR_AgentLlmDispatchAttempts_GuardReleasedAccounting" or
                "TR_AgentLlmOperations_GuardReleasedReservationEvidence" or
                "TR_AgentLlmTokenReservationRecoveries_Immutable")
            .ToDictionary(
                value => GetProperty<string>(value, "Name"),
                StringComparer.Ordinal);
        Assert.Equal(3, triggers.Count);

        var expected = new[]
        {
            (Name: "TR_AgentLlmDispatchAttempts_GuardReleasedAccounting",
                Table: "AgentLlmDispatchAttempts", Events: new[] { "INSERT", "UPDATE" }),
            (Name: "TR_AgentLlmOperations_GuardReleasedReservationEvidence",
                Table: "AgentLlmOperations", Events: new[] { "UPDATE" }),
            (Name: "TR_AgentLlmTokenReservationRecoveries_Immutable",
                Table: "AgentLlmTokenReservationRecoveries", Events: new[] { "UPDATE", "DELETE" })
        };
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());

        foreach (var specification in expected)
        {
            var trigger = triggers[specification.Name];
            Assert.Equal(specification.Table, GetProperty<string>(trigger, "Table"));
            Assert.Equal(specification.Events, GetProperty<string[]>(trigger, "RequiredEvents"));
            Assert.Equal(
                NormalizeSqlModuleDefinition(GetProperty<string>(trigger, "ReviewedDefinition")),
                NormalizeSqlModuleDefinition(ExtractTrigger(schema, specification.Name)));
        }
    }

    [Fact]
    public void NormalizeSqlModuleDefinition_IgnoresCommentsFormattingAndKeywordCase()
    {
        const string reviewed = """
            CREATE OR ALTER TRIGGER agent.Sample
            ON agent.AgentRunAttempts
            AFTER UPDATE
            AS
            BEGIN
                THROW 51045, N'Keep -- and /* text */ It''s Exact', 1;
            END;
            """;
        const string formatted = """
            create /* outer /* nested */ comment */ or alter trigger agent.Sample
            on agent.AgentRunAttempts
            after -- line comment
                update as begin
                throw 51045,N'Keep -- and /* text */ It''s Exact',1; end ;
            """;

        Assert.Equal(
            NormalizeSqlModuleDefinition(reviewed),
            NormalizeSqlModuleDefinition(formatted));
    }

    [Fact]
    public void NormalizeSqlModuleDefinition_PreservesLiteralsTokenBoundariesAndOperators()
    {
        Assert.NotEqual(
            NormalizeSqlModuleDefinition("SELECT N'Case-sensitive evidence';"),
            NormalizeSqlModuleDefinition("SELECT N'case-sensitive evidence';"));
        Assert.NotEqual(
            NormalizeSqlModuleDefinition("FROM inserted AS i"),
            NormalizeSqlModuleDefinition("FROM insertedAS i"));
        Assert.NotEqual(
            NormalizeSqlModuleDefinition("WHERE DeadlineAt <= SYSUTCDATETIME()"),
            NormalizeSqlModuleDefinition("WHERE DeadlineAt < = SYSUTCDATETIME()"));
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_RejectsNoOpDeadlineTriggerWithRequiredFragmentsOnlyInComments()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(
            connectionString,
            """
            CREATE OR ALTER TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline
            ON agent.AgentRunAttempts
            AFTER UPDATE
            AS
            BEGIN
                SET NOCOUNT ON;
                RETURN;

                /*
                    FROM inserted AS i
                    INNER JOIN deleted AS d ON d.RunAttemptId = i.RunAttemptId
                    WHERE i.AuthorizedLlmDispatches > d.AuthorizedLlmDispatches
                      AND i.DeadlineAt <= SYSUTCDATETIME()
                    THROW 51045
                */
            END;
            """);

        var exception = await AssertSchemaRejectedAsync(connectionString);

        Assert.Contains(
            "TRIGGER:agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline definition does not match " +
                "the reviewed canonical definition",
            exception.Message,
            StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task StartupValidator_AcceptsReviewedDeadlineTriggerWithFormattingAndComments()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var trigger = ExtractTrigger(schema, "TR_AgentRunAttempts_EnforceLlmDispatchDeadline");
        var formatted = trigger
            .Replace(
                "CREATE OR ALTER TRIGGER",
                "CREATE /* reviewed module */ OR ALTER TRIGGER",
                StringComparison.Ordinal)
            .Replace(
                "AFTER UPDATE",
                "AFTER -- formatting-only comment\nUPDATE",
                StringComparison.Ordinal)
            .Replace(
                "SET NOCOUNT ON;",
                "SET /* formatting-only comment */ NOCOUNT ON;",
                StringComparison.Ordinal);
        Assert.NotEqual(trigger, formatted);
        await ExecuteAsync(connectionString, formatted);

        var repository = new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
    }

    [Fact]
    public void NormalizePredicate_PreservesMeaningfulBooleanGrouping()
    {
        var intended = NormalizePredicate(
            "[Status] <> 3 OR ([OutputHash] IS NOT NULL AND [VerificationHash] IS NOT NULL)");
        var movedParentheses = NormalizePredicate(
            "([Status] <> 3 OR [OutputHash] IS NOT NULL) AND [VerificationHash] IS NOT NULL");

        Assert.Equal("status<>3oroutputhashisnotnullandverificationhashisnotnull", intended);
        Assert.Equal("(status<>3oroutputhashisnotnull)andverificationhashisnotnull", movedParentheses);
        Assert.NotEqual(intended, movedParentheses);
    }

    [Theory]
    [InlineData("(([Status] <> 3))", "[Status]<>3")]
    [InlineData(
        "(([Status] <> 3 OR (([OutputHash] IS NOT NULL AND [VerificationHash] IS NOT NULL))))",
        "[Status] <> 3 OR ([OutputHash] IS NOT NULL AND [VerificationHash] IS NOT NULL)")]
    public void NormalizePredicate_IgnoresOnlyRedundantGrouping(string first, string second)
    {
        Assert.Equal(NormalizePredicate(first), NormalizePredicate(second));
    }

    [Fact]
    public void NormalizePredicate_DoesNotSplitKeywordsInsideLiteralsOrIdentifiers()
    {
        var normalized = NormalizePredicate(
            "[And] = 'left OR right' AND [Coordinator] = 'A''ND'");

        Assert.Equal("and='left OR right'andcoordinator='A''ND'", normalized);
    }

    [Fact]
    public void NormalizePredicate_EquatesInListWithSqlServerEqualityRewrite()
    {
        Assert.Equal(
            NormalizePredicate("LEN([BaseCommitSha]) IN (40, 64)"),
            NormalizePredicate("len([BaseCommitSha])=(64) OR len([BaseCommitSha])=(40)"));
    }

    [Fact]
    public void NormalizePredicate_EquatesNotInListWithSqlServerNegatedEqualityRewrite()
    {
        Assert.Equal(
            NormalizePredicate("[State] NOT IN (2, 3, 4, 5, 6, 10, 11, 12)"),
            NormalizePredicate(
                "NOT ([State]=(12) OR [State]=(11) OR [State]=(10) OR [State]=(6) " +
                "OR [State]=(5) OR [State]=(4) OR [State]=(3) OR [State]=(2))"));
    }

    [Fact]
    public void NormalizePredicate_EquatesBetweenWithSqlServerRangeRewrite()
    {
        Assert.Equal(
            NormalizePredicate("LEN([TargetReferenceName]) BETWEEN 12 AND 1024"),
            NormalizePredicate(
                "len([TargetReferenceName]) >= (12) AND len([TargetReferenceName]) <= (1024)"));
    }
    private Task<string> CreateSchemaDatabaseAsync() =>
        database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));

    private static async Task<ApprovalOperation> CreateApprovalOperationAsync(
        string connectionString,
        string identity)
    {
        var context = await CreateApprovalContextAsync(connectionString);
        return await PrepareApprovalOperationAsync(context, identity);
    }

    private static async Task<ApprovalContext> CreateApprovalContextAsync(string connectionString)
    {
        var repository = new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        var journalLease = new ActionJournalLease(
            jobId,
            "command-worker-1",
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

        var lease = new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            1,
            journalLease.LeaseOwner,
            journalLease.FencingToken,
            journalLease.WorkerVersion,
            journalLease.OrchestratorVersion,
            1);
        return new ApprovalContext(
            connectionString,
            new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity),
            repository,
            journalLease,
            lease);
    }

    private static async Task<ApprovalOperation> PrepareApprovalOperationAsync(
        ApprovalContext context,
        string identity)
    {
        var contract = CreateCommandExecutionContract();
        var definition = CreateCommandDefinition(context.Lease.RunAttemptId, identity, contract);
        await context.Store.GetOrPrepareAsync(context.Lease, definition);
        return new ApprovalOperation(context, definition, contract);
    }

    private static DurableOperationDefinition CreateCommandDefinition(
        Guid runAttemptId,
        string identity,
        DurableCommandExecutionContract contract)
    {
        const string actionType = "process/command";
        const string actionKey = "command/execute";
        var nodeKey = "workflow/" + identity;
        var inputHash = Hash("operation-input:" + actionType + ":" + actionKey + ":" + identity);
        return new DurableOperationDefinition(
            OperationIdentity.CreateOperationId(runAttemptId, nodeKey, actionKey, actionType, inputHash),
            OperationIdentity.CreateNodeExecutionId(runAttemptId, nodeKey),
            nodeKey,
            Hash("node-input:" + identity),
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
            contract);
    }

    private static DurableCommandExecutionContract CreateCommandExecutionContract() =>
        DurableCommandExecutionContractProtocol.Create(
            new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                DurableCommandExecutionContractProtocol.DockerBackend,
                new string('b', 64)),
            new CommandTargetEnvironmentFingerprint(
                CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
                CommandTargetEnvironmentContractProtocol.DescriptorContractId,
                new string('c', 64)),
            "command-handler/v1",
            new AgentWriterArtifactIdentity(
                AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
                new string('d', 64)));

    private static Task InsertLeasedJobAsync(string connectionString, ActionJournalLease lease) =>
        SqlServerOwnedJobSeed.InsertLeasedJobAsync(
            connectionString,
            lease,
            AgentResourceOwner.LocalDevelopment,
            commandTimeoutSeconds: 120);

    private static async Task<ApprovalTransitionResult> CreateApprovalAsync(
        ApprovalOperation operation,
        Guid? approvalId = null,
        DateTimeOffset? expiresAt = null,
        IReadOnlyDictionary<string, string?>? digestOverrides = null,
        long? fencingToken = null,
        Guid? nodeExecutionId = null)
    {
        await using var connection = new SqlConnection(operation.ConnectionString);
        await connection.OpenAsync();
        await using var command = BuildCreateApprovalCommand(
            operation, approvalId, expiresAt, digestOverrides, fencingToken, nodeExecutionId);
        command.Connection = connection;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new ApprovalTransitionResult(
            reader.GetGuid(0),
            reader.GetByte(2),
            reader.GetDateTimeOffset(5),
            reader.GetBoolean(6));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private static async Task<ApprovalTransitionResult> DecideApprovalAsync(
        ApprovalOperation operation,
        ApprovalTransitionResult pending,
        byte decisionStatus,
        string reasonCode,
        string actorHash,
        string idempotencyHash,
        string? ticketHash)
    {
        await using var connection = new SqlConnection(operation.ConnectionString);
        await connection.OpenAsync();
        await using var command = BuildDecisionApprovalCommand(
            operation, pending, decisionStatus, reasonCode, actorHash, idempotencyHash, ticketHash);
        command.Connection = connection;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new ApprovalTransitionResult(
            reader.GetGuid(0),
            reader.GetByte(2),
            reader.GetDateTimeOffset(4),
            reader.GetBoolean(5));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private static async Task<ApprovalTransitionResult> ExpireApprovalAsync(
        ApprovalOperation operation,
        ApprovalTransitionResult pending)
    {
        await using var connection = new SqlConnection(operation.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.ExpireAgentCommandApprovalRequest";
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
        {
            Value = pending.ApprovalId
        });
        AddApprovalExecutionScope(command, operation, includeLease: false);
        command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt) { Value = 0 });
        command.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
        {
            Value = pending.UpdatedAt
        });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new ApprovalTransitionResult(
            reader.GetGuid(0),
            reader.GetByte(2),
            reader.GetDateTimeOffset(4),
            reader.GetBoolean(5));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private static async Task<ApprovalTransitionResult> ConsumeApprovalAsync(
        ApprovalOperation operation,
        ApprovalTransitionResult granted,
        string workerVersion)
    {
        await using var connection = new SqlConnection(operation.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
            var result = await ConsumeApprovalOnConnectionAsync(
                connection,
                transaction,
                operation,
                granted,
                operation.Lease.LeaseOwner,
                operation.Lease.FencingToken,
                workerVersion);
            await transaction.CommitAsync();
            return result;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    private static async Task<ApprovalTransitionResult> ConsumeApprovalOnConnectionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ApprovalOperation operation,
        ApprovalTransitionResult granted,
        string leaseOwner,
        long fencingToken,
        string workerVersion)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.ConsumeAgentCommandApprovalForDispatch";
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
        {
            Value = granted.ApprovalId
        });
        AddApprovalExecutionScope(command, operation, leaseOwner: leaseOwner, fencingToken: fencingToken);
        command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt) { Value = 1 });
        command.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
        {
            Value = granted.UpdatedAt
        });
        command.Parameters.Add(new SqlParameter("@WorkerVersion", SqlDbType.NVarChar, 128)
        {
            Value = workerVersion
        });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new ApprovalTransitionResult(
            reader.GetGuid(0),
            reader.GetByte(2),
            reader.GetDateTimeOffset(4),
            reader.GetBoolean(5));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private static async Task<byte?> LoadApprovalForDispatchAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ApprovalOperation operation,
        string leaseOwner,
        long fencingToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.LoadAgentCommandApprovalForDispatch";
        AddApprovalExecutionScope(command, operation, leaseOwner: leaseOwner, fencingToken: fencingToken);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        var status = reader.GetByte(6);
        Assert.False(await reader.ReadAsync());
        return status;
    }

    private static async Task AssertNoApprovalForDispatchAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ApprovalOperation operation,
        string leaseOwner,
        long fencingToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.AssertNoAgentCommandApprovalForDispatch";
        AddApprovalExecutionScope(command, operation, leaseOwner: leaseOwner, fencingToken: fencingToken);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(operation.Definition.OperationId, reader.GetGuid(0));
        Assert.False(await reader.ReadAsync());
    }

    private static SqlCommand BuildCreateApprovalCommand(
        ApprovalOperation operation,
        Guid? approvalId = null,
        DateTimeOffset? expiresAt = null,
        IReadOnlyDictionary<string, string?>? digestOverrides = null,
        long? fencingToken = null,
        Guid? nodeExecutionId = null)
    {
        approvalId ??= Guid.NewGuid();
        digestOverrides ??= new Dictionary<string, string?>();
        string? Digest(string name, string? fallback) =>
            digestOverrides.TryGetValue(name, out var value) ? value : fallback;

        var command = new SqlCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.CreateAgentCommandApprovalRequest";
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = approvalId.Value });
        AddApprovalExecutionScope(command, operation, nodeExecutionId, fencingToken);
        AddApprovalProjectScope(command);
        command.Parameters.Add(new SqlParameter("@ExpiresAt", SqlDbType.DateTimeOffset)
        {
            Value = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5)
        });
        command.Parameters.Add(new SqlParameter("@RequestSchemaVersion", SqlDbType.SmallInt) { Value = 1 });
        command.Parameters.Add(new SqlParameter("@CommandFingerprintSchemaVersion", SqlDbType.SmallInt) { Value = 1 });
        command.Parameters.Add(DigestParameter("@CommandFingerprintSha256", Digest("CommandFingerprintSha256", new string('1', 64))));
        command.Parameters.Add(new SqlParameter("@WorkspaceFingerprintSchemaVersion", SqlDbType.SmallInt) { Value = 1 });
        command.Parameters.Add(DigestParameter("@WorkspaceFingerprintSha256", Digest("WorkspaceFingerprintSha256", new string('2', 64))));
        command.Parameters.Add(new SqlParameter("@HardPolicySchemaVersion", SqlDbType.SmallInt) { Value = 1 });
        command.Parameters.Add(DigestParameter("@HardPolicySha256", Digest("HardPolicySha256", new string('3', 64))));
        command.Parameters.Add(new SqlParameter("@AuthorizationPolicySchemaVersion", SqlDbType.SmallInt) { Value = 1 });
        command.Parameters.Add(DigestParameter("@AuthorizationPolicySha256", Digest("AuthorizationPolicySha256", new string('4', 64))));
        command.Parameters.Add(new SqlParameter("@ExecutionEnvironmentSchemaVersion", SqlDbType.SmallInt)
        {
            Value = operation.Contract.EnvironmentSchemaVersion
        });
        command.Parameters.Add(DigestParameter(
            "@ExecutionEnvironmentSha256",
            Digest("ExecutionEnvironmentSha256", operation.Contract.EnvironmentSha256)));
        command.Parameters.Add(new SqlParameter("@TargetEnvironmentSchemaVersion", SqlDbType.SmallInt)
        {
            Value = operation.Contract.TargetEnvironmentSchemaVersion!.Value
        });
        command.Parameters.Add(DigestParameter(
            "@TargetEnvironmentSha256",
            Digest("TargetEnvironmentSha256", operation.Contract.TargetEnvironmentSha256)));
        command.Parameters.Add(new SqlParameter("@ToolArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = operation.Contract.ToolArtifactSchemaVersion!.Value
        });
        command.Parameters.Add(DigestParameter(
            "@ToolArtifactSha256",
            Digest("ToolArtifactSha256", operation.Contract.ToolArtifactSha256)));
        command.Parameters.Add(DigestParameter(
            "@OperationInputHash",
            Digest("OperationInputHash", operation.Definition.InputHash)));
        command.Parameters.Add(new SqlParameter("@RequestReasonCode", SqlDbType.NVarChar, 256)
        {
            Value = "approval.requested"
        });
        command.Parameters.Add(DigestParameter("@ActorSha256", Digest("ActorSha256", new string('5', 64))));
        command.Parameters.Add(DigestParameter(
            "@IdempotencyKeySha256",
            Digest("IdempotencyKeySha256", new string('6', 64))));
        command.Parameters.Add(DigestParameter("@TicketSha256", Digest("TicketSha256", new string('7', 64))));

        return command;
    }

    private static SqlCommand BuildDecisionApprovalCommand(
        ApprovalOperation operation,
        ApprovalTransitionResult pending,
        byte decisionStatus,
        string reasonCode,
        string actorHash,
        string idempotencyHash,
        string? ticketHash)
    {
        var command = new SqlCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.DecideAgentCommandApprovalRequest";
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
        {
            Value = pending.ApprovalId
        });
        AddApprovalExecutionScope(command, operation, includeLease: false);
        AddApprovalProjectScope(command);
        command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt) { Value = 0 });
        command.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
        {
            Value = pending.UpdatedAt
        });
        command.Parameters.Add(new SqlParameter("@DecisionStatus", SqlDbType.TinyInt) { Value = decisionStatus });
        command.Parameters.Add(new SqlParameter("@DecisionReasonCode", SqlDbType.NVarChar, 256)
        {
            Value = reasonCode
        });
        command.Parameters.Add(DigestParameter("@ActorSha256", actorHash));
        command.Parameters.Add(DigestParameter(
            "@DecisionAuthorizationSha256",
            CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
                actorHash, CommandApprovalOperatorRole.Approver, TestProjectScopeSha256)));
        command.Parameters.Add(DigestParameter("@IdempotencyKeySha256", idempotencyHash));
        command.Parameters.Add(DigestParameter("@TicketSha256", ticketHash));
        return command;
    }

    private static void AddApprovalProjectScope(SqlCommand command)
    {
        command.Parameters.Add(new SqlParameter("@ProjectScopeSchemaVersion", SqlDbType.SmallInt)
        {
            Value = AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@ProjectScopeSha256", SqlDbType.VarChar, 128)
        {
            Value = TestProjectScopeSha256
        });
    }

    private static void AddApprovalExecutionScope(
        SqlCommand command,
        ApprovalOperation operation,
        Guid? nodeExecutionId = null,
        long? fencingToken = null,
        string? leaseOwner = null,
        bool includeLease = true)
    {
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.Lease.JobId
        });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.Lease.RunId
        });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.Lease.RunAttemptId
        });
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier)
        {
            Value = nodeExecutionId ?? operation.Definition.NodeExecutionId
        });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.Definition.OperationId
        });
        if (!includeLease)
        {
            return;
        }

        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 400)
        {
            Value = leaseOwner ?? operation.Lease.LeaseOwner
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = fencingToken ?? operation.Lease.FencingToken
        });
    }

    private static SqlParameter[] ApprovalScopeParameters(
        ApprovalOperation operation,
        Guid approvalId) =>
    [
        new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = approvalId },
        new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = operation.Lease.JobId },
        new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = operation.Lease.RunId },
        new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = operation.Lease.RunAttemptId },
        new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.Definition.NodeExecutionId
        },
        new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = operation.Definition.OperationId
        }
    ];

    private static SqlParameter DigestParameter(string name, string? value) =>
        new(name, SqlDbType.VarChar, 128)
        {
            Value = value is null ? DBNull.Value : value
        };

    private static Task<int> CountApprovalsAsync(string connectionString, Guid operationId) =>
        ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalRequests WHERE OperationId = @OperationId;",
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });

    private static Task<int> CountApprovalEventsAsync(string connectionString, Guid approvalId) =>
        ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = approvalId });

    private static async Task AssertSqlExceptionNumberAsync(int expectedNumber, Func<Task> action)
    {
        var exception = await Assert.ThrowsAsync<SqlException>(action);
        Assert.Equal(expectedNumber, exception.Number);
    }

    private static async Task<SqlOutcome> CaptureSqlOutcomeAsync(
        Func<Task<ApprovalTransitionResult>> action)
    {
        try
        {
            return new SqlOutcome(await action(), null);
        }
        catch (SqlException exception)
        {
            return new SqlOutcome(null, exception);
        }
    }

    private static async Task TakeOverLeaseAsync(
        ApprovalContext context,
        string leaseOwner,
        long fencingToken)
    {
        await ExecuteAsync(
            context.ConnectionString,
            """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE agent.AgentJobs
            SET LeaseOwner = @LeaseOwner,
                LeaseExpiresAt = DATEADD(minute, 5, @Now),
                FencingToken = @FencingToken,
                UpdatedAt = @Now
            WHERE JobId = @JobId;

            UPDATE agent.AgentRunAttempts
            SET LeaseOwner = @LeaseOwner,
                LeaseExpiresAt = DATEADD(minute, 5, @Now),
                FencingToken = @FencingToken,
                WorkerVersion = N'worker/v2-compatible',
                UpdatedAt = @Now
            WHERE RunAttemptId = @RunAttemptId;

            UPDATE agent.AgentNodeExecutions
            SET LastFencingToken = @FencingToken
            WHERE RunAttemptId = @RunAttemptId;

            UPDATE operation
            SET LastLeaseOwner = @LeaseOwner,
                LastFencingToken = @FencingToken
            FROM agent.AgentActionOperations AS operation
            INNER JOIN agent.AgentNodeExecutions AS node
                ON node.NodeExecutionId = operation.NodeExecutionId
            WHERE node.RunAttemptId = @RunAttemptId;
            """,
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = leaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = fencingToken },
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = context.Lease.JobId },
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = context.Lease.RunAttemptId
            });
    }

    private static async Task<int> ExecuteAsUserErrorNumberAsync(
        string connectionString,
        string userName,
        string statement)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "EXECUTE AS USER = N'" + userName.Replace("'", "''", StringComparison.Ordinal) + "';\n" +
            "BEGIN TRY\n" +
            "    EXEC sys.sp_executesql @Statement;\n" +
            "    SET @ErrorNumber = -1;\n" +
            "END TRY\n" +
            "BEGIN CATCH\n" +
            "    SET @ErrorNumber = ERROR_NUMBER();\n" +
            "END CATCH;\n" +
            "REVERT;";
        command.Parameters.Add(new SqlParameter("@Statement", SqlDbType.NVarChar, -1) { Value = statement });
        var errorNumber = command.Parameters.Add("@ErrorNumber", SqlDbType.Int);
        errorNumber.Direction = ParameterDirection.InputOutput;
        errorNumber.Value = 0;
        await command.ExecuteNonQueryAsync();
        return (int)errorNumber.Value;
    }

    private static async Task ExecuteOnConnectionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string commandText)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync();
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static Task<InvalidOperationException> AssertSchemaRejectedAsync(string connectionString) =>
        Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SqlServerActionJournalRepository(
                connectionString,
                TestWriterArtifactIdentity.Identity).InitializeAsync());

    private static string DriftSchemaThreeToolArtifactPredicate(string predicate)
    {
        var replacements = new[]
        {
            ("[CommandToolArtifactSchemaVersion]=(1)", "[CommandToolArtifactSchemaVersion]>=(1)"),
            ("[CommandToolArtifactSchemaVersion] = (1)", "[CommandToolArtifactSchemaVersion] >= (1)"),
            ("CommandToolArtifactSchemaVersion=(1)", "CommandToolArtifactSchemaVersion>=(1)"),
            ("CommandToolArtifactSchemaVersion = 1", "CommandToolArtifactSchemaVersion >= 1")
        };
        foreach (var (current, replacement) in replacements)
        {
            if (predicate.Contains(current, StringComparison.Ordinal))
                return predicate.Replace(current, replacement, StringComparison.Ordinal);
        }

        throw new InvalidOperationException(
            "Unable to locate the schema-three command tool artifact predicate.");
    }

    private static string CreateDeveloperToolSessionContractPredicate(string schemaVersionOperator) =>
        $"""
        (
            ToolSessionContractSchemaVersion IS NULL AND
            ToolSessionProtocolId IS NULL AND
            ToolSessionProviderId IS NULL AND
            ToolCatalogSha256 IS NULL
        ) OR (
            ToolSessionContractSchemaVersion IS NOT NULL AND
            ToolSessionProtocolId IS NOT NULL AND
            ToolSessionProviderId IS NOT NULL AND
            ToolCatalogSha256 IS NOT NULL AND
            ToolSessionContractSchemaVersion {schemaVersionOperator} 1 AND
            ToolSessionProtocolId = N'codingagent-tool-session/v1' AND
            ToolSessionProviderId = N'codingagent-developer-tools/in-process/v1' AND
            LEN(ToolCatalogSha256) = 64 AND
            ToolCatalogSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
        )
        """;

    private static string CreateWriterArtifactIdentityPredicate(
        string schemaVersionColumn,
        string digestColumn,
        string schemaVersionOperator) =>
        $"""
        ({schemaVersionColumn} IS NULL AND {digestColumn} IS NULL) OR
        ({schemaVersionColumn} IS NOT NULL AND {digestColumn} IS NOT NULL AND
            {schemaVersionColumn} {schemaVersionOperator} {TestWriterArtifactIdentity.SchemaVersion} AND
            {digestColumn} NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
        """;

    private static string CreateInvalidApprovalLifecycleInsert(byte status) =>
        CreateApprovalLifecycleInsert(status, omitRequiredTerminalEvidence: true);

    private static string CreateApprovalLifecycleInsert(byte status, bool omitRequiredTerminalEvidence)
    {
        var decisionAt = status switch
        {
            3 => "@ExpiresAt",
            4 => "DATEADD(second, 1, @RequestedAt)",
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };
        var decisionActor = status == 3
            ? omitRequiredTerminalEvidence ? "NULL" : "N'system'"
            : "N'approver'";
        var decisionReason = status == 3 ? "N'approval.expired'" : "N'approval.granted'";
        var idempotencyHash = status == 3 ? "NULL" : "REPLICATE('a', 64)";
        // Canonical direct-CHECK fixture evidence, not a real operator authorization.
        var decisionAuthorizationHash = status == 3 ? "NULL" : "REPLICATE('9', 64)";
        var consumedAt = status == 3 ? "NULL" : "DATEADD(second, 2, @RequestedAt)";
        var consumedLeaseOwner = status == 3 ? "NULL" : "N'worker'";
        var consumedFencingToken = status == 4 && !omitRequiredTerminalEvidence ? "1" : "NULL";
        var consumedDispatchCount = status == 3 ? "NULL" : "1";
        var updatedAt = status == 3 ? "@DecisionAt" : consumedAt;

        return $"""
            ALTER TABLE agent.AgentCommandApprovalRequests NOCHECK CONSTRAINT ALL;
            ALTER TABLE agent.AgentCommandApprovalRequests WITH CHECK CHECK CONSTRAINT
                CK_AgentCommandApprovalRequests_Lifecycle;

            DECLARE @RequestedAt datetimeoffset(7) = SYSDATETIMEOFFSET();
            DECLARE @ExpiresAt datetimeoffset(7) = DATEADD(minute, 5, @RequestedAt);
            DECLARE @DecisionAt datetimeoffset(7) = {decisionAt};

            INSERT INTO agent.AgentCommandApprovalRequests
            (
                ApprovalId, JobId, RunId, RunAttemptId, OperationId, NodeExecutionId, Status,
                ProjectScopeSchemaVersion, ProjectScopeSha256, RequestSchemaVersion,
                CommandFingerprintSchemaVersion, CommandFingerprintSha256,
                WorkspaceFingerprintSchemaVersion, WorkspaceFingerprintSha256,
                HardPolicySchemaVersion, HardPolicySha256,
                AuthorizationPolicySchemaVersion, AuthorizationPolicySha256,
                ExecutionEnvironmentSchemaVersion, ExecutionEnvironmentSha256,
                TargetEnvironmentSchemaVersion, TargetEnvironmentSha256,
                ToolArtifactSchemaVersion, ToolArtifactSha256,
                OperationInputHash, RequestReasonCode, RequestedAt, ExpiresAt,
                DecisionAt, DecisionActor, DecisionReasonCode, DecisionTicketHash,
                DecisionIdempotencyKeyHash, DecisionAuthorizationSha256, ConsumedAt, ConsumedLeaseOwner,
                ConsumedFencingToken, ConsumedDispatchCount, UpdatedAt
            )
            VALUES
            (
                NEWID(), NEWID(), NEWID(), NEWID(), NEWID(), NEWID(), {status},
                {AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion}, '{TestProjectScopeSha256}', 1,
                1, REPLICATE('1', 64),
                1, REPLICATE('2', 64),
                1, REPLICATE('3', 64),
                1, REPLICATE('4', 64),
                1, REPLICATE('5', 64),
                1, REPLICATE('6', 64),
                1, REPLICATE('7', 64),
                REPLICATE('8', 64), N'approval.required', @RequestedAt, @ExpiresAt,
                @DecisionAt, {decisionActor}, {decisionReason}, NULL,
                {idempotencyHash}, {decisionAuthorizationHash}, {consumedAt}, {consumedLeaseOwner},
                {consumedFencingToken}, {consumedDispatchCount}, {updatedAt}
            );
            """;
    }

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

    private static async Task<T> ScalarAsync<T>(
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
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? throw new InvalidOperationException("Scalar query returned NULL.")
            : value is T typed ? typed : (T)Convert.ChangeType(value, typeof(T));
    }

    private sealed record ApprovalContext(
        string ConnectionString,
        SqlServerDurableOperationStore Store,
        SqlServerActionJournalRepository Repository,
        ActionJournalLease JournalLease,
        AgentJournalExecutionLease Lease);

    private sealed record ApprovalOperation(
        ApprovalContext Context,
        DurableOperationDefinition Definition,
        DurableCommandExecutionContract Contract)
    {
        public string ConnectionString => Context.ConnectionString;
        public AgentJournalExecutionLease Lease => Context.Lease;
    }

    private sealed record ApprovalTransitionResult(
        Guid ApprovalId,
        byte Status,
        DateTimeOffset UpdatedAt,
        bool IdempotentReplay);

    private sealed record SqlOutcome(ApprovalTransitionResult? Result, SqlException? Exception);

    private static object[] GetStaticValues(Type validatorType, string fieldName)
    {
        var field = validatorType.GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(field);
        return Assert.IsAssignableFrom<IEnumerable>(field.GetValue(null)).Cast<object>().ToArray();
    }

    private static T GetProperty<T>(object value, string name)
    {
        var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        return Assert.IsType<T>(property.GetValue(value));
    }

    private static string? GetNullableStringProperty(object value, string name)
    {
        var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        var propertyValue = property.GetValue(value);
        return propertyValue is null ? null : Assert.IsType<string>(propertyValue);
    }

    private static void AssertApprovalForeignKey(
        (string Table, string Name, string[] ParentColumns, string ReferencedSchema, string ReferencedTable, string[] ReferencedColumns) actual,
        string name,
        string parentColumn,
        string referencedTable,
        string referencedColumn)
    {
        Assert.Equal("AgentCommandApprovalRequests", actual.Table);
        Assert.Equal(name, actual.Name);
        Assert.Equal([parentColumn], actual.ParentColumns);
        Assert.Equal("agent", actual.ReferencedSchema);
        Assert.Equal(referencedTable, actual.ReferencedTable);
        Assert.Equal([referencedColumn], actual.ReferencedColumns);
    }

    private static void AssertApprovalCompositeForeignKey(
        (string Table, string Name, string[] ParentColumns, string ReferencedSchema, string ReferencedTable, string[] ReferencedColumns) actual,
        string name,
        string[] parentColumns,
        string referencedTable,
        string[] referencedColumns)
    {
        Assert.Equal("AgentCommandApprovalRequests", actual.Table);
        Assert.Equal(name, actual.Name);
        Assert.Equal(parentColumns, actual.ParentColumns);
        Assert.Equal("agent", actual.ReferencedSchema);
        Assert.Equal(referencedTable, actual.ReferencedTable);
        Assert.Equal(referencedColumns, actual.ReferencedColumns);
    }

    private static void AssertColumn(
        (string Table, string Column, string Type, short MaxLength, byte Scale, bool Nullable, bool Identity, string? Collation) actual,
        string column,
        string type,
        short maxLength,
        byte scale,
        bool nullable,
        string? collation)
    {
        Assert.Equal("AgentDeveloperSessionResults", actual.Table);
        Assert.Equal(column, actual.Column);
        Assert.Equal(type, actual.Type);
        Assert.Equal(maxLength, actual.MaxLength);
        Assert.Equal(scale, actual.Scale);
        Assert.Equal(nullable, actual.Nullable);
        Assert.Equal(collation, actual.Collation);
    }

    private static string ExtractTrigger(string schema, string triggerName)
    {
        var startMarker = $"CREATE OR ALTER TRIGGER agent.{triggerName}";
        var start = schema.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Trigger {triggerName} was not found in the schema script.");
        var end = schema.IndexOf("\nGO", start, StringComparison.Ordinal);
        Assert.True(end > start, $"Trigger {triggerName} was not terminated by GO.");
        return schema[start..end];
    }

    private static string ExtractProcedure(string schema, string procedureName)
    {
        var startMarker = $"CREATE OR ALTER PROCEDURE agent.{procedureName}";
        var start = schema.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Procedure {procedureName} was not found in the schema script.");
        var end = schema.IndexOf("\nGO", start, StringComparison.Ordinal);
        Assert.True(end > start, $"Procedure {procedureName} was not terminated by GO.");
        return schema[start..end];
    }

    private static bool InvokeSqlModulePredicate(string methodName, params object[] arguments)
    {
        var validatorType = GetValidatorType();
        var method = validatorType.GetMethod(
            methodName,
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        return Assert.IsType<bool>(method.Invoke(null, arguments));
    }

    private static string NormalizeSqlModuleDefinition(string definition)
    {
        var validatorType = GetValidatorType();
        var method = validatorType.GetMethod(
            "NormalizeSqlModuleDefinition",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, [definition]));
    }

    private static string NormalizePredicate(string predicate)
    {
        var validatorType = GetValidatorType();
        var method = validatorType.GetMethod(
            "NormalizePredicate",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, [predicate]));
    }

    private static Type GetValidatorType() =>
        typeof(SqlServerActionJournalRepository).Assembly.GetType(
            "CodingAgent.Api.Journal.SqlServerActionJournalSchemaValidator",
            throwOnError: true)!;

    private static string GetStringProperty(object value, string name)
    {
        var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        return Assert.IsType<string>(property.GetValue(value));
    }
}




