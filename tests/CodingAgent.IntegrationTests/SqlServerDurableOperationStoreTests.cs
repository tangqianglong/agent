using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed partial class SqlServerDurableOperationStoreTests(
    SqlServerAgentJobStoreDatabase database,
    Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void SchemaScript_DefinesImmutableObservationContractAndMinimalPermissions()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalized = Regex.Replace(script, @"\s+", " ");

        Assert.Contains("CREATE TABLE agent.AgentActionObservations", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT UQ_AgentActionObservations_OperationSequence UNIQUE NONCLUSTERED (OperationId, ObservationSequence)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentActionObservations_ReceiptSize CHECK (DATALENGTH(ReceiptJson) <= 4000000)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ALTER TABLE agent.AgentActionObservations WITH CHECK", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ExpectedReceiptSchemaVersion smallint NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CK_AgentActionOperations_ExpectedReceiptSchemaVersion CHECK ( ExpectedReceiptSchemaVersion IS NULL OR ExpectedReceiptSchemaVersion > 0 )",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "IF COL_LENGTH(N'agent.AgentActionOperations', N'ExpectedReceiptSchemaVersion') IS NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LEN(ReceiptJson)", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "ExpectedReceiptSchemaVersion smallint NOT NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);

        Assert.Contains("CommandExecutionContractSchemaVersion smallint NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandExecutionBackend nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandToolContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandToolArtifactSchemaVersion smallint NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandToolArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandTargetEnvironmentSchemaVersion smallint NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandTargetEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandTargetEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentActionOperations_CommandExecutionContract CHECK", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CommandToolContractId NOT LIKE '%[^-0-9A-Za-z/._]%'", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CommandToolContractId NOT LIKE '%[^0-9A-Za-z/._-]%'", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ALTER TABLE agent.AgentActionOperations WITH CHECK CHECK CONSTRAINT CK_AgentActionOperations_CommandExecutionContract", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE agent.AgentActionOperations SET CommandEnvironmentSha256", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE agent.AgentActionOperations SET CommandTargetEnvironment", normalized, StringComparison.OrdinalIgnoreCase);

        var observationGrants = script
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Contains("OBJECT::agent.AgentActionObservations", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Equal(
            ["GRANT SELECT, INSERT ON OBJECT::agent.AgentActionObservations TO coding_agent_runtime;"],
            observationGrants,
            StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(observationGrants, line =>
            Regex.IsMatch(line, @"\b(UPDATE|DELETE|ALTER|CONTROL)\b", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task GetOrPrepareAsync_RejectsUnregisteredActionTypeBeforeDatabaseAccess()
    {
        var jobId = Guid.NewGuid();
        var lease = new AgentJournalExecutionLease(
            jobId,
            OperationIdentity.CreateRunId(jobId, 1),
            OperationIdentity.CreateRunAttemptId(jobId, 1),
            1,
            "contract-worker",
            1,
            "worker/v1",
            "orchestrator/v1",
            1);
        var definition = CreateDefinition(
            lease.RunAttemptId,
            "unsupported-action-type",
            actionType: "network/request",
            actionKey: "request/send");
        var store = new SqlServerDurableOperationStore("Server=unused-for-contract-validation");

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(lease, definition));

        Assert.Contains("no registered observation contract", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task CommandExecutionContract_IsPersistedExactlyAndFrozenAcrossResume()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "command-execution-contract");
        var expected = Assert.IsType<DurableCommandExecutionContract>(definition.CommandExecutionContract);

        var prepared = await store.GetOrPrepareAsync(foundation.Lease, definition);
        var resumed = await store.GetOrPrepareAsync(foundation.Lease, definition);

        Assert.Equal(prepared, resumed);
        Assert.Equal(expected.SchemaVersion, await ScalarAsync<short>(connectionString,
            $"SELECT CommandExecutionContractSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.EnvironmentSchemaVersion, await ScalarAsync<short>(connectionString,
            $"SELECT CommandEnvironmentSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.EnvironmentSha256, await ScalarAsync<string>(connectionString,
            $"SELECT CommandEnvironmentSha256 FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.Backend, await ScalarAsync<string>(connectionString,
            $"SELECT CommandExecutionBackend FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.EnvironmentDescriptorContractId, await ScalarAsync<string>(connectionString,
            $"SELECT CommandEnvironmentDescriptorContractId FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.BackendContractId, await ScalarAsync<string>(connectionString,
            $"SELECT CommandBackendContractId FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.LifecycleContractId, await ScalarAsync<string>(connectionString,
            $"SELECT CommandLifecycleContractId FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.CaptureContractId, await ScalarAsync<string>(connectionString,
            $"SELECT CommandCaptureContractId FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.RoutingContractId, await ScalarAsync<string>(connectionString,
            $"SELECT CommandRoutingContractId FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.ToolContractId, await ScalarAsync<string>(connectionString,
            $"SELECT CommandToolContractId FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.ToolArtifactSchemaVersion, await ScalarAsync<short>(connectionString,
            $"SELECT CommandToolArtifactSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.ToolArtifactSha256, await ScalarAsync<string>(connectionString,
            $"SELECT CommandToolArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.TargetEnvironmentSchemaVersion, await ScalarAsync<short>(connectionString,
            $"SELECT CommandTargetEnvironmentSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.TargetEnvironmentDescriptorContractId, await ScalarAsync<string>(connectionString,
            $"SELECT CommandTargetEnvironmentDescriptorContractId FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(expected.TargetEnvironmentSha256, await ScalarAsync<string>(connectionString,
            $"SELECT CommandTargetEnvironmentSha256 FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));

        var changedEnvironment = definition with
        {
            CommandExecutionContract = CreateCommandExecutionContract(new string('c', 64))
        };
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, changedEnvironment));

        var changedBackend = definition with
        {
            CommandExecutionContract = CreateCommandExecutionContract(
                new string('d', 64),
                DurableCommandExecutionContractProtocol.HostBackend)
        };
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, changedBackend));

        var changedTargetEnvironment = definition with
        {
            CommandExecutionContract = CreateCommandExecutionContract(
                targetEnvironmentSha256: new string('d', 64))
        };
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, changedTargetEnvironment));

        var changedToolArtifact = definition with
        {
            CommandExecutionContract = CreateCommandExecutionContract(
                toolArtifactSha256: new string('e', 64))
        };
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, changedToolArtifact));
    }

    [SqlServerConfiguredFact]
    public async Task PersistedPartialCommandExecutionContract_FailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "partial-command-execution-contract");
        await store.GetOrPrepareAsync(foundation.Lease, definition);

        await ExecuteAsync(connectionString, $"""
            ALTER TABLE agent.AgentActionOperations NOCHECK CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            UPDATE agent.AgentActionOperations
            SET CommandCaptureContractId = NULL
            WHERE OperationId = '{definition.OperationId}';
            """);

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:partial-contract"));
        Assert.Contains("partial command execution contract envelope", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task PersistedTargetEnvironmentContract_PartialAndCorruptShapesFailClosed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var partial = CreateDefinition(foundation.Lease.RunAttemptId, "partial-target-environment");
        var corrupt = CreateDefinition(foundation.Lease.RunAttemptId, "corrupt-target-environment");
        await store.GetOrPrepareAsync(foundation.Lease, partial);
        await store.GetOrPrepareAsync(foundation.Lease, corrupt);

        await ExecuteAsync(connectionString, $"""
            ALTER TABLE agent.AgentActionOperations NOCHECK CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            UPDATE agent.AgentActionOperations
            SET CommandTargetEnvironmentSha256 = NULL
            WHERE OperationId = '{partial.OperationId}';
            UPDATE agent.AgentActionOperations
            SET CommandTargetEnvironmentSha256 = REPLICATE('C', 64)
            WHERE OperationId = '{corrupt.OperationId}';
            """);

        var partialException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, partial));
        Assert.Contains("partial command execution contract envelope", partialException.Message, StringComparison.Ordinal);

        var corruptException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, corrupt));
        Assert.Contains("non-current command execution contract envelope", corruptException.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task PersistedToolArtifactIdentity_PartialAndInvalidShapesFailClosed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var partial = CreateDefinition(foundation.Lease.RunAttemptId, "partial-tool-artifact");
        var unsupported = CreateDefinition(foundation.Lease.RunAttemptId, "unsupported-tool-artifact");
        var nonCanonical = CreateDefinition(foundation.Lease.RunAttemptId, "non-canonical-tool-artifact");
        await store.GetOrPrepareAsync(foundation.Lease, partial);
        await store.GetOrPrepareAsync(foundation.Lease, unsupported);
        await store.GetOrPrepareAsync(foundation.Lease, nonCanonical);

        await ExecuteAsync(connectionString, $"""
            ALTER TABLE agent.AgentActionOperations NOCHECK CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSha256 = NULL
            WHERE OperationId = '{partial.OperationId}';
            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSchemaVersion = 2
            WHERE OperationId = '{unsupported.OperationId}';
            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSha256 = REPLICATE('D', 64)
            WHERE OperationId = '{nonCanonical.OperationId}';
            """);

        var partialException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, partial));
        Assert.Contains("partial command execution contract envelope", partialException.Message, StringComparison.Ordinal);

        foreach (var definition in new[] { unsupported, nonCanonical })
        {
            var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                store.GetOrPrepareAsync(foundation.Lease, definition));
            Assert.Contains("non-current command execution contract envelope", exception.Message, StringComparison.Ordinal);
        }
    }

    [SqlServerConfiguredFact]
    public async Task LegacySchemaOne_IsRejectedWhileActiveButRemainsReadableAsTerminalHistory()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var active = CreateDefinition(foundation.Lease.RunAttemptId, "active-legacy-schema-one");
        var terminal = CreateDefinition(foundation.Lease.RunAttemptId, "terminal-legacy-schema-one");
        await store.GetOrPrepareAsync(foundation.Lease, active);
        await store.GetOrPrepareAsync(foundation.Lease, terminal);

        const string receipt = "{\"exitCode\":0,\"stdout\":\"ok\"}";
        var receiptHash = Hash(receipt);
        await store.AuthorizeDispatchAsync(
            foundation.Lease, terminal.OperationId, "process:terminal-legacy-schema-one");
        await store.ObserveAsync(
            foundation.Lease, terminal.OperationId, "command.result", receipt, receiptHash, 1);
        await store.VerifyAsync(foundation.Lease, terminal.OperationId, receiptHash);

        await ExecuteAsync(connectionString, $"""
            UPDATE agent.AgentActionOperations
            SET CommandExecutionContractSchemaVersion = 1,
                CommandEnvironmentDescriptorContractId = N'{DurableCommandExecutionContractProtocol.LegacyDockerEnvironmentDescriptorContractId}',
                CommandTargetEnvironmentSchemaVersion = NULL,
                CommandTargetEnvironmentDescriptorContractId = NULL,
                CommandTargetEnvironmentSha256 = NULL,
                CommandToolArtifactSchemaVersion = NULL,
                CommandToolArtifactSha256 = NULL
            WHERE OperationId IN ('{active.OperationId}', '{terminal.OperationId}');
            """);

        var activeException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, active));
        Assert.Contains("non-current command execution contract envelope", activeException.Message, StringComparison.Ordinal);

        var recoveredTerminal = await store.GetOrPrepareAsync(foundation.Lease, terminal);
        Assert.Equal(DurableOperationStatus.Verified, recoveredTerminal.Status);
        Assert.Equal(receiptHash, recoveredTerminal.ReceiptHash);
    }

    [SqlServerConfiguredFact]
    public async Task PreviousSchemaThree_IsRejectedWhileActiveButRemainsReadableAsTerminalHistory()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var active = CreateDefinition(foundation.Lease.RunAttemptId, "active-previous-schema-three");
        var terminal = CreateDefinition(foundation.Lease.RunAttemptId, "terminal-previous-schema-three");
        await store.GetOrPrepareAsync(foundation.Lease, active);
        await store.GetOrPrepareAsync(foundation.Lease, terminal);

        const string receipt = "{\"exitCode\":0,\"stdout\":\"ok\"}";
        var receiptHash = Hash(receipt);
        await store.AuthorizeDispatchAsync(
            foundation.Lease, terminal.OperationId, "process:terminal-previous-schema-three");
        await store.ObserveAsync(
            foundation.Lease, terminal.OperationId, "command.result", receipt, receiptHash, 1);
        await store.VerifyAsync(foundation.Lease, terminal.OperationId, receiptHash);

        await ExecuteAsync(connectionString, $"""
            UPDATE agent.AgentActionOperations
            SET CommandExecutionContractSchemaVersion = 3,
                CommandEnvironmentDescriptorContractId = N'{DurableCommandExecutionContractProtocol.PreviousDockerEnvironmentDescriptorContractId}',
                CommandTargetEnvironmentSchemaVersion = 1,
                CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'
            WHERE OperationId IN ('{active.OperationId}', '{terminal.OperationId}');
            """);

        var activeException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, active));
        Assert.Contains("non-current command execution contract envelope", activeException.Message, StringComparison.Ordinal);

        var recoveredTerminal = await store.GetOrPrepareAsync(foundation.Lease, terminal);
        Assert.Equal(DurableOperationStatus.Verified, recoveredTerminal.Status);
        Assert.Equal(receiptHash, recoveredTerminal.ReceiptHash);
    }

    [SqlServerConfiguredFact]
    public async Task PersistedLegacyNullCommandExecutionContract_FailsClosedWithoutBackfill()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "legacy-null-command-execution-contract");
        await store.GetOrPrepareAsync(foundation.Lease, definition);

        await ExecuteAsync(connectionString, $"""
            ALTER TABLE agent.AgentActionOperations NOCHECK CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            UPDATE agent.AgentActionOperations
            SET CommandExecutionContractSchemaVersion = NULL,
                CommandEnvironmentSchemaVersion = NULL,
                CommandEnvironmentSha256 = NULL,
                CommandExecutionBackend = NULL,
                CommandEnvironmentDescriptorContractId = NULL,
                CommandBackendContractId = NULL,
                CommandLifecycleContractId = NULL,
                CommandCaptureContractId = NULL,
                CommandRoutingContractId = NULL,
                CommandToolContractId = NULL,
                CommandTargetEnvironmentSchemaVersion = NULL,
                CommandTargetEnvironmentDescriptorContractId = NULL,
                CommandTargetEnvironmentSha256 = NULL,
                CommandToolArtifactSchemaVersion = NULL,
                CommandToolArtifactSha256 = NULL
            WHERE OperationId = '{definition.OperationId}';
            """);

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:legacy-contract"));
        Assert.Contains("does not contain an immutable command execution contract envelope", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync<int>(connectionString, $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{definition.OperationId}'
              AND CommandToolArtifactSchemaVersion IS NULL
              AND CommandToolArtifactSha256 IS NULL;
            """));
    }

    [SqlServerConfiguredFact]
    public async Task PersistedNonCommandExecutionContract_FailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(
            foundation.Lease.RunAttemptId,
            "unexpected-file-command-execution-contract",
            actionType: "file/update",
            actionKey: "mutate/contract");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        var contract = CreateCommandExecutionContract();

        await ExecuteAsync(connectionString, $"""
            ALTER TABLE agent.AgentActionOperations NOCHECK CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            UPDATE agent.AgentActionOperations
            SET CommandExecutionContractSchemaVersion = {contract.SchemaVersion},
                CommandEnvironmentSchemaVersion = {contract.EnvironmentSchemaVersion},
                CommandEnvironmentSha256 = '{contract.EnvironmentSha256}',
                CommandExecutionBackend = N'{contract.Backend}',
                CommandEnvironmentDescriptorContractId = N'{contract.EnvironmentDescriptorContractId}',
                CommandBackendContractId = N'{contract.BackendContractId}',
                CommandLifecycleContractId = N'{contract.LifecycleContractId}',
                CommandCaptureContractId = N'{contract.CaptureContractId}',
                CommandRoutingContractId = N'{contract.RoutingContractId}',
                CommandToolContractId = N'{contract.ToolContractId}',
                CommandToolArtifactSchemaVersion = {contract.ToolArtifactSchemaVersion},
                CommandToolArtifactSha256 = '{contract.ToolArtifactSha256}'
            WHERE OperationId = '{definition.OperationId}';
            """);

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "file:unexpected-contract"));
        Assert.Contains("unexpected command execution contract envelope", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Migration_IsIdempotentTrustedAndAcceptedByStartupValidator()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);

        await database.ApplySchemaAsync(connectionString);
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentActionOperations
                DROP CONSTRAINT CK_AgentActionOperations_ExpectedReceiptSchemaVersion;
            ALTER TABLE agent.AgentActionOperations DROP COLUMN ExpectedReceiptSchemaVersion;
            ALTER TABLE agent.AgentActionOperations
                DROP CONSTRAINT CK_AgentActionOperations_CommandExecutionContract;
            ALTER TABLE agent.AgentActionOperations DROP COLUMN
                CommandTargetEnvironmentSchemaVersion,
                CommandTargetEnvironmentDescriptorContractId,
                CommandTargetEnvironmentSha256;
            """);
        await database.ApplySchemaAsync(connectionString);
        await database.ApplySchemaAsync(connectionString);
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*) FROM sys.foreign_keys
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
              AND name = N'FK_AgentActionObservations_Operation'
              AND is_disabled = 0 AND is_not_trusted = 0;
            """));
        Assert.Equal(5, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*) FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionObservations')
              AND is_disabled = 0 AND is_not_trusted = 0
              AND name IN
              (
                  N'CK_AgentActionObservations_Sequence',
                  N'CK_AgentActionObservations_ReceiptSchemaVersion',
                  N'CK_AgentActionObservations_Fencing',
                  N'CK_AgentActionObservations_ReceiptSize',
                  N'CK_AgentActionObservations_WriterArtifactIdentity'
              );
            """));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM sys.columns
            WHERE object_id = OBJECT_ID(N'agent.AgentActionOperations')
              AND name = N'ExpectedReceiptSchemaVersion'
              AND system_type_id = TYPE_ID(N'smallint')
              AND is_nullable = 1;
            """));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM sys.default_constraints AS value
            INNER JOIN sys.columns AS column_value
                ON column_value.object_id = value.parent_object_id
               AND column_value.column_id = value.parent_column_id
            WHERE value.parent_object_id = OBJECT_ID(N'agent.AgentActionOperations')
              AND column_value.name = N'ExpectedReceiptSchemaVersion';
            """));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*) FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations')
              AND name = N'CK_AgentActionOperations_ExpectedReceiptSchemaVersion'
              AND is_disabled = 0 AND is_not_trusted = 0;
            """));
        Assert.Equal(3, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM sys.columns
            WHERE object_id = OBJECT_ID(N'agent.AgentActionOperations')
              AND name IN
              (
                  N'CommandTargetEnvironmentSchemaVersion',
                  N'CommandTargetEnvironmentDescriptorContractId',
                  N'CommandTargetEnvironmentSha256'
              )
              AND is_nullable = 1;
            """));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*) FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentActionOperations')
              AND name = N'CK_AgentActionOperations_CommandExecutionContract'
              AND is_disabled = 0 AND is_not_trusted = 0;
            """));
    }

    [Fact]
    public void PersistedEventSequenceAdvanceBoundary_PreservesLastValueAndRejectsExhaustionWithoutDisclosure()
    {
        var operationId = Guid.Parse("89c3f96a-da54-48ee-b5cf-90c964d0434c");

        Assert.Equal(
            int.MaxValue,
            SqlServerDurableOperationStore.AdvancePersistedEventSequence(int.MaxValue - 1, operationId));

        var exception = Assert.Throws<DurableOperationIntegrityException>(() =>
            SqlServerDurableOperationStore.AdvancePersistedEventSequence(int.MaxValue, operationId));

        AssertEventSequenceExhaustionIsOpaque(exception, operationId);
    }

    [SqlServerConfiguredFact]
    public async Task Lifecycle_FreezesSingleDispatchAndRecoversObservedAndVerifiedSnapshots()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var first = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var second = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "lifecycle");

        var prepared = await first.GetOrPrepareAsync(foundation.Lease, definition);
        Assert.Equal(DurableOperationStatus.Prepared, prepared.Status);
        Assert.Equal(0, prepared.DispatchCount);
        Assert.Equal(
            definition.ReceiptSchemaVersion,
            await ScalarAsync<short>(
                connectionString,
                $"SELECT ExpectedReceiptSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));

        var dispatched = await first.AuthorizeDispatchAsync(
            foundation.Lease, definition.OperationId, "process:build:lifecycle");
        var duplicateAuthorization = await second.AuthorizeDispatchAsync(
            foundation.Lease, definition.OperationId, "process:build:lifecycle");
        Assert.True(dispatched.DispatchGranted);
        Assert.True(dispatched.DispatchOwnedByCurrentLease);
        Assert.False(duplicateAuthorization.DispatchGranted);
        Assert.True(duplicateAuthorization.DispatchOwnedByCurrentLease);
        Assert.Equal(DurableOperationStatus.Dispatched, duplicateAuthorization.Snapshot.Status);
        Assert.Equal(1, duplicateAuthorization.Snapshot.DispatchCount);
        Assert.Equal(dispatched.Snapshot, duplicateAuthorization.Snapshot);
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            second.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:other"));

        const string receipt = "{\"exitCode\":0,\"stdout\":\"ok\"}";
        var receiptHash = Hash(receipt);
        var observed = await first.ObserveAsync(
            foundation.Lease, definition.OperationId, "command.result", receipt, receiptHash, 1);
        Assert.Equal(DurableOperationStatus.Observed, observed.Status);
        Assert.Equal(receipt, observed.ReceiptJson);
        Assert.Equal(receiptHash, observed.ReceiptHash);
        Assert.Equal((short)1, observed.ReceiptSchemaVersion);

        var recoveredObserved = await second.GetOrPrepareAsync(foundation.Lease, definition);
        Assert.Equal(observed, recoveredObserved);
        Assert.Equal(DurableOperationStatus.Observed, recoveredObserved.Status);

        var verified = await second.VerifyAsync(foundation.Lease, definition.OperationId, receiptHash);
        Assert.Equal(DurableOperationStatus.Verified, verified.Status);
        Assert.Equal(receipt, verified.ReceiptJson);
        Assert.Equal(receiptHash, verified.ReceiptHash);
        Assert.Equal(verified, await first.GetOrPrepareAsync(foundation.Lease, definition));
        var verifiedAuthorization = await first.AuthorizeDispatchAsync(
            foundation.Lease, definition.OperationId, "process:build:lifecycle");
        Assert.False(verifiedAuthorization.DispatchGranted);
        Assert.Equal(verified, verifiedAuthorization.Snapshot);
        Assert.Equal(verified, await first.ObserveAsync(
            foundation.Lease, definition.OperationId, "command.result", receipt, receiptHash, 1));

        const string driftedReceipt = "{\"exitCode\":0,\"stdout\":\"different\"}";
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            first.ObserveAsync(
                foundation.Lease,
                definition.OperationId,
                "command.result",
                driftedReceipt,
                Hash(driftedReceipt),
                1));

        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT DispatchCount FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionObservations;"));
        Assert.Equal(4, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperationEvents;"));
    }

    [SqlServerConfiguredFact]
    public async Task AuthorizeDispatchEventSequenceExhaustion_RejectsBeforeDispatchMutation()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "dispatch-sequence-exhaustion");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await SetEventSequenceAsync(connectionString, definition.OperationId, int.MaxValue);

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.AuthorizeDispatchAsync(
                foundation.Lease,
                definition.OperationId,
                "process:dispatch-sequence-exhaustion"));

        AssertEventSequenceExhaustionIsOpaque(exception, definition.OperationId);
        Assert.Equal((byte)DurableOperationStatus.Prepared, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT DispatchCount FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(int.MaxValue, await ScalarAsync<int>(
            connectionString,
            $"SELECT EventSequence FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{definition.OperationId}'
              AND ExternalIdentity IS NULL
              AND DispatchWriterArtifactSchemaVersion IS NULL
              AND DispatchWriterArtifactSha256 IS NULL;
            """));
    }

    [SqlServerConfiguredFact]
    public async Task ObserveEventSequenceExhaustion_RejectsBeforeReceiptOrOperationMutation()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "observe-sequence-exhaustion");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:observe-sequence-exhaustion");
        await SetEventSequenceAsync(connectionString, definition.OperationId, int.MaxValue);
        const string receipt = "{\"exitCode\":0,\"stdout\":\"sequence-boundary\"}";

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.ObserveAsync(
                foundation.Lease,
                definition.OperationId,
                "command.result",
                receipt,
                Hash(receipt),
                1));

        AssertEventSequenceExhaustionIsOpaque(exception, definition.OperationId);
        Assert.Equal((byte)DurableOperationStatus.Dispatched, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(int.MaxValue, await ScalarAsync<int>(
            connectionString,
            $"SELECT EventSequence FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionObservations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(2, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{definition.OperationId}'
              AND OutputHash IS NULL
              AND OutputRef IS NULL
              AND ObservedAt IS NULL;
            """));
    }

    [SqlServerConfiguredFact]
    public async Task VerifyEventSequenceExhaustion_RejectsBeforeVerificationMutation()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "verify-sequence-exhaustion");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:verify-sequence-exhaustion");
        const string receipt = "{\"exitCode\":0,\"stdout\":\"verify-boundary\"}";
        var receiptHash = Hash(receipt);
        await store.ObserveAsync(
            foundation.Lease,
            definition.OperationId,
            "command.result",
            receipt,
            receiptHash,
            1);
        await SetEventSequenceAsync(connectionString, definition.OperationId, int.MaxValue);

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.VerifyAsync(foundation.Lease, definition.OperationId, receiptHash));

        AssertEventSequenceExhaustionIsOpaque(exception, definition.OperationId);
        Assert.Equal((byte)DurableOperationStatus.Observed, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(int.MaxValue, await ScalarAsync<int>(
            connectionString,
            $"SELECT EventSequence FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionObservations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(3, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{definition.OperationId}'
              AND VerificationHash IS NULL
              AND VerificationRef IS NULL
              AND VerifiedAt IS NULL;
            """));
    }

    [SqlServerConfiguredFact]
    public async Task ManualRecoveryEventSequenceExhaustion_RejectsBeforeRecoveryMutation()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "recovery-sequence-exhaustion");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:recovery-sequence-exhaustion");
        await SetEventSequenceAsync(connectionString, definition.OperationId, int.MaxValue);

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.MarkManualRecoveryAsync(
                foundation.Lease,
                definition.OperationId,
                "unknown_dispatch",
                "receipt_missing"));

        AssertEventSequenceExhaustionIsOpaque(exception, definition.OperationId);
        Assert.Equal((byte)DurableOperationStatus.Dispatched, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(int.MaxValue, await ScalarAsync<int>(
            connectionString,
            $"SELECT EventSequence FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(2, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{definition.OperationId}'
              AND FailureClass IS NULL
              AND RetryDisposition IS NULL
              AND ErrorCode IS NULL
              AND FailedAt IS NULL;
            """));
    }

    [SqlServerConfiguredFact]
    public async Task WriterArtifactProvenance_IsPhaseSpecificImmutableAndFailsClosedAcrossBuilds()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var current = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var incompatibleSha256 = new string('b', 64);
        var incompatible = new SqlServerDurableOperationStore(
            connectionString,
            new AgentWriterArtifactIdentity(TestWriterArtifactIdentity.SchemaVersion, incompatibleSha256));
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "writer-provenance");

        var prepared = await current.GetOrPrepareAsync(foundation.Lease, definition);
        Assert.Equal(DurableOperationStatus.Prepared, prepared.Status);
        await AssertOperationWriterIdentityAsync(
            connectionString,
            definition.OperationId,
            TestWriterArtifactIdentity.SchemaVersion,
            TestWriterArtifactIdentity.Sha256,
            dispatchExpected: false);
        Assert.Equal(prepared, await current.GetOrPrepareAsync(foundation.Lease, definition));

        var incompatiblePrepare = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            incompatible.GetOrPrepareAsync(foundation.Lease, definition));
        AssertWriterDigestIsPrivate(incompatiblePrepare, incompatibleSha256);
        var incompatibleDispatchBeforeAuthorization = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            incompatible.AuthorizeDispatchAsync(
                foundation.Lease,
                definition.OperationId,
                "process:writer-provenance"));
        AssertWriterDigestIsPrivate(incompatibleDispatchBeforeAuthorization, incompatibleSha256);

        var dispatched = await current.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:writer-provenance");
        Assert.True(dispatched.DispatchGranted);
        await AssertOperationWriterIdentityAsync(
            connectionString,
            definition.OperationId,
            TestWriterArtifactIdentity.SchemaVersion,
            TestWriterArtifactIdentity.Sha256,
            dispatchExpected: true);
        var duplicateDispatch = await current.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:writer-provenance");
        Assert.False(duplicateDispatch.DispatchGranted);
        await AssertOperationWriterIdentityAsync(
            connectionString,
            definition.OperationId,
            TestWriterArtifactIdentity.SchemaVersion,
            TestWriterArtifactIdentity.Sha256,
            dispatchExpected: true);

        var incompatibleDispatch = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            incompatible.AuthorizeDispatchAsync(
                foundation.Lease,
                definition.OperationId,
                "process:writer-provenance"));
        AssertWriterDigestIsPrivate(incompatibleDispatch, incompatibleSha256);

        const string receipt = "{\"exitCode\":0,\"stdout\":\"writer-provenance\"}";
        var receiptHash = Hash(receipt);
        var observed = await current.ObserveAsync(
            foundation.Lease,
            definition.OperationId,
            "command.result",
            receipt,
            receiptHash,
            1);
        Assert.Equal(DurableOperationStatus.Observed, observed.Status);
        await AssertObservationWriterIdentityAsync(
            connectionString,
            definition.OperationId,
            TestWriterArtifactIdentity.SchemaVersion,
            TestWriterArtifactIdentity.Sha256);
        Assert.Equal(observed, await current.ObserveAsync(
            foundation.Lease,
            definition.OperationId,
            "command.result",
            receipt,
            receiptHash,
            1));
        await AssertObservationWriterIdentityAsync(
            connectionString,
            definition.OperationId,
            TestWriterArtifactIdentity.SchemaVersion,
            TestWriterArtifactIdentity.Sha256);

        var incompatibleObservation = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            incompatible.ObserveAsync(
                foundation.Lease,
                definition.OperationId,
                "command.result",
                receipt,
                receiptHash,
                1));
        AssertWriterDigestIsPrivate(incompatibleObservation, incompatibleSha256);

        var legacyDefinition = CreateDefinition(foundation.Lease.RunAttemptId, "legacy-writer-provenance");
        await current.GetOrPrepareAsync(foundation.Lease, legacyDefinition);
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentActionOperations
            SET PreparedWriterArtifactSchemaVersion = NULL,
                PreparedWriterArtifactSha256 = NULL
            WHERE OperationId = @OperationId;
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = legacyDefinition.OperationId });
        var legacyException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            current.GetOrPrepareAsync(foundation.Lease, legacyDefinition));
        Assert.Contains("does not contain immutable prepare writer-artifact provenance", legacyException.Message, StringComparison.Ordinal);
        AssertWriterDigestIsPrivate(legacyException, incompatibleSha256);
    }

    [SqlServerConfiguredFact]
    public async Task ReviewedWriterArtifactHandoff_IsDirectionalPhaseScopedImmutableAndRuntimeBounded()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var source = TestWriterArtifactIdentity.Identity;
        var target = new AgentWriterArtifactIdentity(
            TestWriterArtifactIdentity.SchemaVersion,
            new string('b', 64));
        var now = new DateTimeOffset(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
        var sourceStore = new SqlServerDurableOperationStore(connectionString, source);

        var fullyWrittenDefinition = CreateDefinition(
            foundation.Lease.RunAttemptId,
            "reviewed-writer-fully-written");
        await sourceStore.GetOrPrepareAsync(foundation.Lease, fullyWrittenDefinition);
        await sourceStore.AuthorizeDispatchAsync(
            foundation.Lease,
            fullyWrittenDefinition.OperationId,
            "process:reviewed-writer-fully-written");
        const string fullyWrittenReceipt = "{\"exitCode\":0,\"stdout\":\"source\"}";
        await sourceStore.ObserveAsync(
            foundation.Lease,
            fullyWrittenDefinition.OperationId,
            "command.result",
            fullyWrittenReceipt,
            Hash(fullyWrittenReceipt),
            1);

        foreach (var phases in new[]
                 {
                     new[] { "prepare", "dispatch", "observation" },
                     new[] { "run-attempt", "dispatch", "observation" },
                     new[] { "run-attempt", "prepare", "observation" },
                     new[] { "run-attempt", "prepare", "dispatch" }
                 })
        {
            var incompletePolicy = WriterCompatibilityPolicy(source, target, now, phases);
            var incompleteTarget = new SqlServerDurableOperationStore(
                connectionString,
                target,
                incompletePolicy,
                new FixedTimeProvider(now));
            var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                incompleteTarget.GetOrPrepareAsync(foundation.Lease, fullyWrittenDefinition));
            AssertWriterDigestIsPrivate(exception, target.Sha256);
        }

        var fullPolicy = WriterCompatibilityPolicy(
            source,
            target,
            now,
            "run-attempt",
            "prepare",
            "dispatch",
            "observation");
        var fullTarget = new SqlServerDurableOperationStore(
            connectionString,
            target,
            fullPolicy,
            new FixedTimeProvider(now));
        var recovered = await fullTarget.GetOrPrepareAsync(foundation.Lease, fullyWrittenDefinition);
        Assert.Equal(DurableOperationStatus.Observed, recovered.Status);
        var expiredTarget = new SqlServerDurableOperationStore(
            connectionString,
            target,
            fullPolicy,
            new FixedTimeProvider(now.AddDays(2)));
        var expiredException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            expiredTarget.GetOrPrepareAsync(foundation.Lease, fullyWrittenDefinition));
        AssertWriterDigestIsPrivate(expiredException, target.Sha256);

        var dispatchDefinition = CreateDefinition(
            foundation.Lease.RunAttemptId,
            "reviewed-writer-dispatch-handoff");
        await sourceStore.GetOrPrepareAsync(foundation.Lease, dispatchDefinition);
        var preparePolicy = WriterCompatibilityPolicy(
            source,
            target,
            now,
            "run-attempt",
            "prepare");
        var dispatchTarget = new SqlServerDurableOperationStore(
            connectionString,
            target,
            preparePolicy,
            new FixedTimeProvider(now));
        var dispatch = await dispatchTarget.AuthorizeDispatchAsync(
            foundation.Lease,
            dispatchDefinition.OperationId,
            "process:reviewed-writer-dispatch-handoff");
        Assert.True(dispatch.DispatchGranted);
        Assert.Equal(source.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT PreparedWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{dispatchDefinition.OperationId}';"));
        Assert.Equal(target.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT DispatchWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{dispatchDefinition.OperationId}';"));
        var reverseDispatchException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            sourceStore.AuthorizeDispatchAsync(
                foundation.Lease,
                dispatchDefinition.OperationId,
                "process:reviewed-writer-dispatch-handoff"));
        AssertWriterDigestIsPrivate(reverseDispatchException, target.Sha256);

        var observationDefinition = CreateDefinition(
            foundation.Lease.RunAttemptId,
            "reviewed-writer-observation-handoff");
        await sourceStore.GetOrPrepareAsync(foundation.Lease, observationDefinition);
        await sourceStore.AuthorizeDispatchAsync(
            foundation.Lease,
            observationDefinition.OperationId,
            "process:reviewed-writer-observation-handoff");
        var prepareDispatchPolicy = WriterCompatibilityPolicy(
            source,
            target,
            now,
            "run-attempt",
            "prepare",
            "dispatch");
        var observationTarget = new SqlServerDurableOperationStore(
            connectionString,
            target,
            prepareDispatchPolicy,
            new FixedTimeProvider(now));
        const string targetReceipt = "{\"exitCode\":0,\"stdout\":\"target\"}";
        var observed = await observationTarget.ObserveAsync(
            foundation.Lease,
            observationDefinition.OperationId,
            "command.result",
            targetReceipt,
            Hash(targetReceipt),
            1);
        Assert.Equal(DurableOperationStatus.Observed, observed.Status);
        await AssertObservationWriterIdentityAsync(
            connectionString,
            observationDefinition.OperationId,
            target.SchemaVersion,
            target.Sha256);
        Assert.Equal(observed, await observationTarget.ObserveAsync(
            foundation.Lease,
            observationDefinition.OperationId,
            "command.result",
            targetReceipt,
            Hash(targetReceipt),
            1));
        var reverseObservationException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            sourceStore.GetOrPrepareAsync(foundation.Lease, observationDefinition));
        AssertWriterDigestIsPrivate(reverseObservationException, target.Sha256);
    }

    [SqlServerConfiguredFact]
    public async Task WriterArtifactIdentityChecks_RejectPartialUnsupportedAndNonCanonicalValues()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "writer-checks");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:writer-checks");
        const string receipt = "{\"exitCode\":0}";
        await store.ObserveAsync(
            foundation.Lease,
            definition.OperationId,
            "command.result",
            receipt,
            Hash(receipt),
            1);

        async Task RejectOperationAsync(string phase, short? schemaVersion, string? sha256)
        {
            var exception = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
                connectionString,
                $"""
                UPDATE agent.AgentActionOperations
                SET {phase}WriterArtifactSchemaVersion = @SchemaVersion,
                    {phase}WriterArtifactSha256 = @Sha256
                WHERE OperationId = @OperationId;
                """,
                new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = (object?)schemaVersion ?? DBNull.Value },
                new SqlParameter("@Sha256", SqlDbType.Char, 64) { Value = (object?)sha256 ?? DBNull.Value },
                new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId }));
            Assert.Equal(547, exception.Number);
        }

        async Task RejectObservationAsync(short? schemaVersion, string? sha256)
        {
            var exception = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
                connectionString,
                """
                UPDATE agent.AgentActionObservations
                SET WriterArtifactSchemaVersion = @SchemaVersion,
                    WriterArtifactSha256 = @Sha256
                WHERE OperationId = @OperationId;
                """,
                new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = (object?)schemaVersion ?? DBNull.Value },
                new SqlParameter("@Sha256", SqlDbType.Char, 64) { Value = (object?)sha256 ?? DBNull.Value },
                new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId }));
            Assert.Equal(547, exception.Number);
        }

        foreach (var phase in new[] { "Prepared", "Dispatch" })
        {
            await RejectOperationAsync(phase, null, TestWriterArtifactIdentity.Sha256);
            await RejectOperationAsync(phase, TestWriterArtifactIdentity.SchemaVersion, null);
            await RejectOperationAsync(phase, 2, TestWriterArtifactIdentity.Sha256);
            await RejectOperationAsync(
                phase,
                TestWriterArtifactIdentity.SchemaVersion,
                TestWriterArtifactIdentity.Sha256.ToUpperInvariant());
            await RejectOperationAsync(phase, TestWriterArtifactIdentity.SchemaVersion, "g" + new string('a', 63));
        }

        await RejectObservationAsync(null, TestWriterArtifactIdentity.Sha256);
        await RejectObservationAsync(TestWriterArtifactIdentity.SchemaVersion, null);
        await RejectObservationAsync(2, TestWriterArtifactIdentity.Sha256);
        await RejectObservationAsync(
            TestWriterArtifactIdentity.SchemaVersion,
            TestWriterArtifactIdentity.Sha256.ToUpperInvariant());
        await RejectObservationAsync(TestWriterArtifactIdentity.SchemaVersion, "g" + new string('a', 63));
    }


    [SqlServerConfiguredFact]
    public async Task ExpectedReceiptContract_IsFrozenAndObservationVersionMismatchIsAtomic()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "receipt-contract");

        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.GetOrPrepareAsync(
                foundation.Lease,
                definition with { ReceiptSchemaVersion = 2 }));
        await store.AuthorizeDispatchAsync(
            foundation.Lease, definition.OperationId, "process:receipt-contract");

        const string receipt = "{\"exitCode\":0}";
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.ObserveAsync(
                foundation.Lease,
                definition.OperationId,
                "command.result",
                receipt,
                Hash(receipt),
                2));

        Assert.Equal(
            (byte)DurableOperationStatus.Dispatched,
            await ScalarAsync<byte>(
                connectionString,
                $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionObservations WHERE OperationId = '{definition.OperationId}';"));

        var observed = await store.ObserveAsync(
            foundation.Lease,
            definition.OperationId,
            "command.result",
            receipt,
            Hash(receipt),
            definition.ReceiptSchemaVersion);
        Assert.Equal(DurableOperationStatus.Observed, observed.Status);
    }

    [SqlServerConfiguredFact]
    public async Task LegacyNullExpectedReceiptContract_CannotAuthorizeDispatch()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "legacy-null-receipt-contract");

        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await ExecuteAsync(
            connectionString,
            $"UPDATE agent.AgentActionOperations SET ExpectedReceiptSchemaVersion = NULL WHERE OperationId = '{definition.OperationId}';");

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.AuthorizeDispatchAsync(
                foundation.Lease, definition.OperationId, "process:legacy-null"));
        Assert.Contains("expected receipt schema version", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT DispatchCount FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
    }

    [SqlServerConfiguredFact]
    public async Task FileCreateLifecycle_PersistsFileResultAndRecoversVerifiedSnapshot()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var first = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var second = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(
            foundation.Lease.RunAttemptId,
            "file-create-lifecycle",
            actionType: "file/create",
            actionKey: "mutate/4f5c2d");

        await first.GetOrPrepareAsync(foundation.Lease, definition);
        await first.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "filesystem:workspace-generation-1:4f5c2d");
        const string receipt = "{\"contract\":\"file-result-receipt/v1\",\"afterExists\":true}";
        var receiptHash = Hash(receipt);

        var observed = await first.ObserveAsync(
            foundation.Lease,
            definition.OperationId,
            "file.result",
            receipt,
            receiptHash,
            1);
        Assert.Equal(DurableOperationStatus.Observed, observed.Status);
        Assert.Equal(receipt, observed.ReceiptJson);
        Assert.Equal(receiptHash, observed.ReceiptHash);

        var recovered = await second.GetOrPrepareAsync(foundation.Lease, definition);
        Assert.Equal(observed, recovered);
        var verified = await second.VerifyAsync(foundation.Lease, definition.OperationId, receiptHash);
        Assert.Equal(DurableOperationStatus.Verified, verified.Status);
        Assert.Equal(verified, await first.GetOrPrepareAsync(foundation.Lease, definition));
        Assert.Equal("file.result", await ScalarAsync<string>(
            connectionString,
            $"SELECT ObservationType FROM agent.AgentActionObservations WHERE OperationId = '{definition.OperationId}';"));
    }

    [SqlServerConfiguredTheory]
    [InlineData("file/create", "command.result")]
    [InlineData("process/command", "file.result")]
    public async Task ObserveAsync_RejectsObservationTypeThatDoesNotMatchActionContract(
        string actionType,
        string observationType)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(
            foundation.Lease.RunAttemptId,
            "observation-contract-" + actionType.Replace('/', '-'),
            actionType,
            actionType == "process/command" ? "command/execute" : "mutate/contract");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "external:observation-contract");
        const string receipt = "{}";

        var exception = await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.ObserveAsync(
                foundation.Lease,
                definition.OperationId,
                observationType,
                receipt,
                Hash(receipt),
                1));

        Assert.Contains("requires observation type", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionObservations;"));
        Assert.Equal((byte)DurableOperationStatus.Dispatched, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
    }

    [SqlServerConfiguredFact]
    public async Task Recovery_RejectsPersistedFileObservationTypeDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(
            foundation.Lease.RunAttemptId,
            "file-observation-drift",
            actionType: "file/update",
            actionKey: "mutate/drift");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "filesystem:observation-drift");
        const string receipt = "{\"afterExists\":true}";
        await store.ObserveAsync(
            foundation.Lease,
            definition.OperationId,
            "file.result",
            receipt,
            Hash(receipt),
            1);

        await ExecuteAsync(
            connectionString,
            "UPDATE agent.AgentActionObservations SET ObservationType = N'command.result' WHERE OperationId = @OperationId;",
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId });

        var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, definition));
        Assert.Contains("valid immutable receipt", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task AuthorizeDispatch_ConcurrentCallersGrantExactlyOnce()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "concurrent-authorization");
        await new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity)
            .GetOrPrepareAsync(foundation.Lease, definition);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<DurableDispatchAuthorization> AuthorizeAsync() => Task.Run(async () =>
        {
            await start.Task;
            return await new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity).AuthorizeDispatchAsync(
                foundation.Lease,
                definition.OperationId,
                "process:concurrent");
        });

        var first = AuthorizeAsync();
        var second = AuthorizeAsync();
        start.SetResult();
        var authorizations = await Task.WhenAll(first, second);

        Assert.Single(authorizations, authorization => authorization.DispatchGranted);
        Assert.All(authorizations, authorization =>
        {
            Assert.True(authorization.DispatchOwnedByCurrentLease);
            Assert.Equal(DurableOperationStatus.Dispatched, authorization.Snapshot.Status);
            Assert.Equal(1, authorization.Snapshot.DispatchCount);
        });
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT DispatchCount FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}' AND EventType = N'Dispatched';"));
    }

    [SqlServerConfiguredFact]
    public async Task AuthorizeDispatch_AfterFencedTakeoverReportsUnknownPreviousLeaseWithoutGrant()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "takeover-authorization");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        var initial = await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:takeover");
        Assert.True(initial.DispatchGranted);

        var takeoverLease = foundation.Lease with
        {
            LeaseOwner = "command-worker-takeover",
            FencingToken = foundation.Lease.FencingToken + 1
        };
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentJobs
            SET LeaseOwner = @LeaseOwner, FencingToken = @FencingToken,
                LeaseExpiresAt = DATEADD(minute, 5, SYSUTCDATETIME()), UpdatedAt = SYSUTCDATETIME()
            WHERE JobId = @JobId;
            """,
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = takeoverLease.LeaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = takeoverLease.FencingToken },
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = takeoverLease.JobId });

        var takeover = await store.AuthorizeDispatchAsync(
            takeoverLease,
            definition.OperationId,
            "process:takeover");

        Assert.False(takeover.DispatchGranted);
        Assert.False(takeover.DispatchOwnedByCurrentLease);
        Assert.Equal(DurableOperationStatus.Dispatched, takeover.Snapshot.Status);
        Assert.Equal(1, takeover.Snapshot.DispatchCount);
    }

    [SqlServerConfiguredFact]
    public async Task Observe_RollsBackReceiptStateAndEventAsOneSerializableTransaction()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "atomic-observe");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:atomic");
        await ExecuteAsync(
            connectionString,
            """
            CREATE TRIGGER agent.TR_AgentActionOperationEvents_RejectObserved
            ON agent.AgentActionOperationEvents
            AFTER INSERT
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE EventType = N'Observed')
                    THROW 51090, 'Injected observed-event failure.', 1;
            END;
            """);

        const string receipt = "{\"exitCode\":0}";
        await Assert.ThrowsAsync<SqlException>(() =>
            store.ObserveAsync(foundation.Lease, definition.OperationId, "command.result", receipt, Hash(receipt), 1));

        Assert.Equal(0, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionObservations;"));
        Assert.Equal((byte)DurableOperationStatus.Dispatched, await ScalarAsync<byte>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(2, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperationEvents;"));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}' AND OutputHash IS NOT NULL;"));
    }

    [SqlServerConfiguredFact]
    public async Task ReceiptLimits_UseCharacterPrecheckAndDataLengthIncludingTrailingSpaces()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "receipt-size");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:size");

        var tooManyCharacters = new string('x', DurableOperationPayloadLimits.MaximumReceiptCharacters + 1);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ObserveAsync(foundation.Lease, definition.OperationId, "command.result", tooManyCharacters, Hash("unused"), 1));

        var oversizedTrailingSpaces = new string(' ', DurableOperationPayloadLimits.MaximumReceiptCharacters + 1);
        var sqlException = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            connectionString,
            """
            INSERT agent.AgentActionObservations
            (
                OperationId, ObservationSequence, ObservationType, ReceiptSchemaVersion,
                ReceiptHash, ReceiptJson, LeaseOwner, FencingToken, WorkerVersion, CapturedAt
            )
            VALUES
            (
                @OperationId, 1, N'command.result', 1,
                @ReceiptHash, @ReceiptJson, N'size-test', 1, N'worker/v1', SYSUTCDATETIME()
            );
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId },
            new SqlParameter("@ReceiptHash", SqlDbType.Char, 64) { Value = Hash(oversizedTrailingSpaces) },
            new SqlParameter("@ReceiptJson", SqlDbType.NVarChar, -1) { Value = oversizedTrailingSpaces }));
        Assert.Equal(547, sqlException.Number);

        await ExecuteAsync(
            connectionString,
            "ALTER TABLE agent.AgentActionObservations NOCHECK CONSTRAINT CK_AgentActionObservations_ReceiptSize;");
        await ExecuteAsync(
            connectionString,
            """
            INSERT agent.AgentActionObservations
            (
                OperationId, ObservationSequence, ObservationType, ReceiptSchemaVersion,
                ReceiptHash, ReceiptJson, LeaseOwner, FencingToken, WorkerVersion, CapturedAt
            )
            VALUES (@OperationId, 1, N'command.result', 1, @ReceiptHash, @ReceiptJson,
                    N'size-test', 1, N'worker/v1', SYSUTCDATETIME());
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId },
            new SqlParameter("@ReceiptHash", SqlDbType.Char, 64) { Value = Hash(oversizedTrailingSpaces) },
            new SqlParameter("@ReceiptJson", SqlDbType.NVarChar, -1) { Value = oversizedTrailingSpaces });
        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, definition));
        await ExecuteAsync(
            connectionString,
            """
            DELETE FROM agent.AgentActionObservations WHERE OperationId = @OperationId;
            ALTER TABLE agent.AgentActionObservations WITH CHECK
                CHECK CONSTRAINT CK_AgentActionObservations_ReceiptSize;
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId });

        var maximumTrailingSpaces = new string(' ', DurableOperationPayloadLimits.MaximumReceiptCharacters);
        var observed = await store.ObserveAsync(
            foundation.Lease,
            definition.OperationId,
            "command.result",
            maximumTrailingSpaces,
            Hash(maximumTrailingSpaces),
            1);
        Assert.Equal(DurableOperationPayloadLimits.MaximumReceiptCharacters, observed.ReceiptJson?.Length);
        Assert.Equal(DurableOperationPayloadLimits.MaximumReceiptStorageBytes, await ScalarAsync<long>(
            connectionString,
            "SELECT CONVERT(bigint, DATALENGTH(ReceiptJson)) FROM agent.AgentActionObservations;"));
    }

    [SqlServerConfiguredFact]
    public async Task RecoveryRead_RejectsPersistedReceiptHashDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "receipt-hash-drift");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:hash-drift");
        const string receipt = "{\"exitCode\":0,\"stdout\":\"stable\"}";
        await store.ObserveAsync(foundation.Lease, definition.OperationId, "command.result", receipt, Hash(receipt), 1);

        await ExecuteAsync(
            connectionString,
            "UPDATE agent.AgentActionObservations SET ReceiptHash = @Hash WHERE OperationId = @OperationId;",
            new SqlParameter("@Hash", SqlDbType.Char, 64) { Value = Hash("different-receipt") },
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId });

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, definition));
    }

    [SqlServerConfiguredFact]
    public async Task StaleFenceAndTerminalRunAttemptRejectRecoveryReadsAndWrites()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "fencing");
        await store.GetOrPrepareAsync(foundation.Lease, definition);

        var currentLease = foundation.Lease with { LeaseOwner = "command-worker-2", FencingToken = 2 };
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentJobs
            SET LeaseOwner = @LeaseOwner, FencingToken = @FencingToken,
                LeaseExpiresAt = DATEADD(minute, 5, SYSUTCDATETIME()), UpdatedAt = SYSUTCDATETIME()
            WHERE JobId = @JobId;
            """,
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = currentLease.LeaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = currentLease.FencingToken },
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = currentLease.JobId });

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.GetOrPrepareAsync(foundation.Lease, definition));
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:stale"));
        Assert.Equal(DurableOperationStatus.Prepared,
            (await store.GetOrPrepareAsync(currentLease, definition)).Status);

        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentRunAttempts
            SET Status = @Status,
                FinalizationTargetStatus = @Status,
                FinalizationStartedAt = SYSUTCDATETIME(),
                CompletedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = @RunAttemptId;
            """,
            new SqlParameter("@Status", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Succeeded },
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = currentLease.RunAttemptId });

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.GetOrPrepareAsync(currentLease, definition));
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.AuthorizeDispatchAsync(currentLease, definition.OperationId, "process:terminal"));
    }

    [SqlServerConfiguredFact]
    public async Task DispatchedOperation_CanEnterManualRecoveryExactlyOnce()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "manual-recovery");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(foundation.Lease, definition.OperationId, "process:unknown-outcome");

        var incompatibleIdentity = new AgentWriterArtifactIdentity(
            TestWriterArtifactIdentity.SchemaVersion,
            new string('b', 64));
        var quarantineStore = new SqlServerDurableOperationStore(connectionString, incompatibleIdentity);
        var normalMutationException = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            quarantineStore.GetOrPrepareAsync(foundation.Lease, definition));
        AssertWriterDigestIsPrivate(normalMutationException, incompatibleIdentity.Sha256);

        var recovered = await quarantineStore.MarkManualRecoveryAsync(
            foundation.Lease, definition.OperationId, "unknown_dispatch", "receipt_missing");
        Assert.Equal(DurableOperationStatus.ManualRecovery, recovered.Status);
        Assert.Equal("unknown_dispatch", recovered.FailureClass);
        Assert.Equal("receipt_missing", recovered.ErrorCode);
        Assert.Equal("manual_recovery", recovered.RetryDisposition);
        Assert.Equal(recovered, await quarantineStore.MarkManualRecoveryAsync(
            foundation.Lease, definition.OperationId, "unknown_dispatch", "receipt_missing"));
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            quarantineStore.MarkManualRecoveryAsync(
                foundation.Lease, definition.OperationId, "different", "receipt_missing"));
        Assert.Equal(3, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperationEvents;"));
    }

    [SqlServerConfiguredFact]
    public async Task Observe_ConcurrentConflictingReceiptsCommitsExactlyOneAuthoritativeObservation()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "conflicting-observations");
        var firstStore = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var secondStore = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        await firstStore.GetOrPrepareAsync(foundation.Lease, definition);
        await firstStore.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:conflicting-observations");

        const string firstReceipt = "{\"exitCode\":0,\"stdout\":\"first\"}";
        const string secondReceipt = "{\"exitCode\":0,\"stdout\":\"second\"}";
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(DurableOperationSnapshot? Snapshot, Exception? Error)> ObserveAsync(
            SqlServerDurableOperationStore store,
            string receipt)
        {
            await start.Task;
            try
            {
                return (await store.ObserveAsync(
                    foundation.Lease,
                    definition.OperationId,
                    "command.result",
                    receipt,
                    Hash(receipt),
                    1), null);
            }
            catch (Exception exception)
            {
                return (null, exception);
            }
        }

        var first = ObserveAsync(firstStore, firstReceipt);
        var second = ObserveAsync(secondStore, secondReceipt);
        start.SetResult();
        var attempts = await Task.WhenAll(first, second);

        var winner = Assert.Single(attempts, attempt => attempt.Snapshot is not null).Snapshot!;
        var loser = Assert.Single(attempts, attempt => attempt.Error is not null).Error!;
        Assert.IsType<DurableOperationDeterminismException>(loser);
        Assert.Equal(DurableOperationStatus.Observed, winner.Status);
        Assert.Contains(winner.ReceiptJson, new[] { firstReceipt, secondReceipt });
        Assert.Equal(Hash(winner.ReceiptJson!), winner.ReceiptHash);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionObservations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(winner.ReceiptJson, await ScalarAsync<string>(
            connectionString,
            $"SELECT ReceiptJson FROM agent.AgentActionObservations WHERE OperationId = '{definition.OperationId}';"));
        Assert.Equal(winner, await firstStore.GetOrPrepareAsync(foundation.Lease, definition));
    }

    [SqlServerConfiguredFact]
    public async Task ObserveAndManualRecovery_ConcurrentCallersCommitExactlyOneTerminalDecision()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "observation-manual-recovery-race");
        var observationStore = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var recoveryStore = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        await observationStore.GetOrPrepareAsync(foundation.Lease, definition);
        await observationStore.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:observation-manual-recovery-race");

        const string receipt = "{\"exitCode\":0,\"stdout\":\"observed\"}";
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(DurableOperationSnapshot? Snapshot, Exception? Error)> ObserveAsync()
        {
            await start.Task;
            try
            {
                return (await observationStore.ObserveAsync(
                    foundation.Lease,
                    definition.OperationId,
                    "command.result",
                    receipt,
                    Hash(receipt),
                    1), null);
            }
            catch (Exception exception)
            {
                return (null, exception);
            }
        }

        async Task<(DurableOperationSnapshot? Snapshot, Exception? Error)> RecoverAsync()
        {
            await start.Task;
            try
            {
                return (await recoveryStore.MarkManualRecoveryAsync(
                    foundation.Lease,
                    definition.OperationId,
                    "unknown_dispatch",
                    "receipt_missing"), null);
            }
            catch (Exception exception)
            {
                return (null, exception);
            }
        }

        var observation = ObserveAsync();
        var recovery = RecoverAsync();
        start.SetResult();
        var attempts = await Task.WhenAll(observation, recovery);

        var winner = Assert.Single(attempts, attempt => attempt.Snapshot is not null).Snapshot!;
        var loser = Assert.Single(attempts, attempt => attempt.Error is not null).Error!;
        Assert.IsType<DurableOperationIntegrityException>(loser);
        Assert.Contains(
            winner.Status,
            new[] { DurableOperationStatus.Observed, DurableOperationStatus.ManualRecovery });
        Assert.Equal((int)winner.Status, await ScalarAsync<int>(
            connectionString,
            $"SELECT Status FROM agent.AgentActionOperations WHERE OperationId = '{definition.OperationId}';"));

        var receiptCount = await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionObservations WHERE OperationId = '{definition.OperationId}';");
        if (winner.Status == DurableOperationStatus.Observed)
        {
            Assert.Equal(1, receiptCount);
            Assert.Equal(receipt, winner.ReceiptJson);
            Assert.Null(winner.FailureClass);
        }
        else
        {
            Assert.Equal(0, receiptCount);
            Assert.Equal("unknown_dispatch", winner.FailureClass);
            Assert.Equal("receipt_missing", winner.ErrorCode);
        }

        Assert.Equal(3, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}';"));
    }

    [SqlServerConfiguredFact]
    public async Task ManualRecoveryWinner_RejectsLateObservationWithoutMutatingRecoveryEvidence()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity);
        var definition = CreateDefinition(foundation.Lease.RunAttemptId, "manual-recovery-late-observation");
        await store.GetOrPrepareAsync(foundation.Lease, definition);
        await store.AuthorizeDispatchAsync(
            foundation.Lease,
            definition.OperationId,
            "process:manual-recovery-late-observation");
        var recovered = await store.MarkManualRecoveryAsync(
            foundation.Lease,
            definition.OperationId,
            "unknown_dispatch",
            "receipt_missing");

        const string lateReceipt = "{\"exitCode\":0,\"stdout\":\"late\"}";
        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.ObserveAsync(
                foundation.Lease,
                definition.OperationId,
                "command.result",
                lateReceipt,
                Hash(lateReceipt),
                1));

        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionObservations WHERE OperationId = '{definition.OperationId}';"));
        var persisted = await store.MarkManualRecoveryAsync(
            foundation.Lease,
            definition.OperationId,
            "unknown_dispatch",
            "receipt_missing");
        Assert.Equal(recovered, persisted);
        Assert.Equal("unknown_dispatch", persisted.FailureClass);
        Assert.Equal("receipt_missing", persisted.ErrorCode);
        Assert.Equal(3, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{definition.OperationId}';"));
    }

    public static TheoryData<string> ObservationSchemaDrifts => new()
    {
        { "DROP TABLE agent.AgentActionObservations;" },
        { "ALTER TABLE agent.AgentActionObservations ALTER COLUMN ObservationType nvarchar(101) NOT NULL;" },
        {
            """
            ALTER TABLE agent.AgentActionObservations DROP CONSTRAINT PK_AgentActionObservations;
            ALTER TABLE agent.AgentActionObservations
                ADD CONSTRAINT PK_AgentActionObservations PRIMARY KEY NONCLUSTERED (ObservationId);
            """
        },
        {
            """
            ALTER TABLE agent.AgentActionObservations DROP CONSTRAINT UQ_AgentActionObservations_OperationSequence;
            ALTER TABLE agent.AgentActionObservations
                ADD CONSTRAINT UQ_AgentActionObservations_OperationSequence UNIQUE (OperationId);
            """
        },
        { "ALTER TABLE agent.AgentActionObservations NOCHECK CONSTRAINT FK_AgentActionObservations_Operation;" },
        {
            """
            ALTER TABLE agent.AgentActionObservations DROP CONSTRAINT FK_AgentActionObservations_Operation;
            ALTER TABLE agent.AgentActionObservations WITH CHECK
                ADD CONSTRAINT FK_AgentActionObservations_Operation
                FOREIGN KEY (OperationId) REFERENCES agent.AgentNodeExecutions(NodeExecutionId);
            """
        },
        {
            """
            ALTER TABLE agent.AgentActionObservations DROP CONSTRAINT CK_AgentActionObservations_Sequence;
            ALTER TABLE agent.AgentActionObservations WITH CHECK
                ADD CONSTRAINT CK_AgentActionObservations_Sequence CHECK (ObservationSequence > 0);
            """
        },
        { "ALTER TABLE agent.AgentActionObservations NOCHECK CONSTRAINT CK_AgentActionObservations_ReceiptSize;" },
        {
            """
            ALTER TABLE agent.AgentActionOperations
                DROP CONSTRAINT CK_AgentActionOperations_ExpectedReceiptSchemaVersion;
            ALTER TABLE agent.AgentActionOperations DROP COLUMN ExpectedReceiptSchemaVersion;
            """
        },
        { "ALTER TABLE agent.AgentActionOperations NOCHECK CONSTRAINT CK_AgentActionOperations_ExpectedReceiptSchemaVersion;" },
        {
            """
            DROP INDEX IX_AgentRunAttempts_JobStatus ON agent.AgentRunAttempts;
            CREATE NONCLUSTERED INDEX IX_AgentRunAttempts_JobStatus
                ON agent.AgentRunAttempts(JobId, Status, AttemptNo ASC);
            """
        },
        {
            """
            DROP INDEX IX_AgentActionOperations_Resume ON agent.AgentActionOperations;
            CREATE NONCLUSTERED INDEX IX_AgentActionOperations_Resume
                ON agent.AgentActionOperations(Status, DispatchedAt, PreparedAt)
                INCLUDE (NodeExecutionId, ActionType, ReplayClass, InputHash, ExternalIdentity);
            """
        }
    };

    [SqlServerConfiguredTheory]
    [MemberData(nameof(ObservationSchemaDrifts))]
    public async Task StartupValidator_RejectsDurableOperationObservationAndResumeIndexSchemaDrift(string driftSql)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        await ExecuteAsync(connectionString, driftSql);

        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => repository.InitializeAsync());
        Assert.Contains("schema is incompatible", exception.Message, StringComparison.OrdinalIgnoreCase);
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

        return new Foundation(
            repository,
            journalLease,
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

    private static DurableOperationDefinition CreateDefinition(
        Guid runAttemptId,
        string identity,
        string actionType = "process/command",
        string actionKey = "command/execute",
        DurableCommandExecutionContract? commandExecutionContract = null)
    {
        var nodeKey = "workflow/" + identity;
        var inputHash = Hash($"operation-input:{actionType}:{actionKey}:{identity}");
        commandExecutionContract ??= string.Equals(actionType, "process/command", StringComparison.Ordinal)
            ? CreateCommandExecutionContract()
            : null;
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
            commandExecutionContract);
    }

    private static DurableCommandExecutionContract CreateCommandExecutionContract(
        string? environmentSha256 = null,
        string backend = DurableCommandExecutionContractProtocol.DockerBackend,
        string? targetEnvironmentSha256 = null,
        string? toolArtifactSha256 = null)
    {
        environmentSha256 ??= new string('b', 64);
        targetEnvironmentSha256 ??= new string('c', 64);
        toolArtifactSha256 ??= new string('d', 64);
        return DurableCommandExecutionContractProtocol.Create(
            new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                backend,
                environmentSha256),
            new CommandTargetEnvironmentFingerprint(
                CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
                CommandTargetEnvironmentContractProtocol.DescriptorContractId,
                targetEnvironmentSha256),
            "command-handler/v1",
            new AgentWriterArtifactIdentity(
                AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
                toolArtifactSha256));
    }

    private static Task InsertLeasedJobAsync(string connectionString, ActionJournalLease lease) =>
        SqlServerOwnedJobSeed.InsertLeasedJobAsync(connectionString, lease, AgentResourceOwner.LocalDevelopment, 120);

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

    private static async Task AssertOperationWriterIdentityAsync(
        string connectionString,
        Guid operationId,
        short expectedSchemaVersion,
        string expectedSha256,
        bool dispatchExpected)
    {
        Assert.Equal(expectedSchemaVersion, await ScalarAsync<short>(
            connectionString,
            $"SELECT PreparedWriterArtifactSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
        Assert.Equal(expectedSha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT PreparedWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
        Assert.Equal(dispatchExpected ? 0 : 1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{operationId}'
              AND DispatchWriterArtifactSchemaVersion IS NULL
              AND DispatchWriterArtifactSha256 IS NULL;
            """));
        if (!dispatchExpected) return;

        Assert.Equal(expectedSchemaVersion, await ScalarAsync<short>(
            connectionString,
            $"SELECT DispatchWriterArtifactSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
        Assert.Equal(expectedSha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT DispatchWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
    }

    private static async Task AssertObservationWriterIdentityAsync(
        string connectionString,
        Guid operationId,
        short expectedSchemaVersion,
        string expectedSha256)
    {
        Assert.Equal(expectedSchemaVersion, await ScalarAsync<short>(
            connectionString,
            $"SELECT WriterArtifactSchemaVersion FROM agent.AgentActionObservations WHERE OperationId = '{operationId}';"));
        Assert.Equal(expectedSha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT WriterArtifactSha256 FROM agent.AgentActionObservations WHERE OperationId = '{operationId}';"));
    }

    private static Task SetEventSequenceAsync(string connectionString, Guid operationId, int eventSequence) =>
        ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentActionOperations
            SET EventSequence = @EventSequence
            WHERE OperationId = @OperationId;
            """,
            new SqlParameter("@EventSequence", SqlDbType.Int) { Value = eventSequence },
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });

    private static void AssertEventSequenceExhaustionIsOpaque(
        DurableOperationIntegrityException exception,
        Guid operationId)
    {
        Assert.Contains(operationId.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains("EventSequence", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(int.MaxValue.ToString(), exception.ToString(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
    }

    private static void AssertWriterDigestIsPrivate(Exception exception, string incompatibleSha256)
    {
        Assert.DoesNotContain(TestWriterArtifactIdentity.Sha256, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(incompatibleSha256, exception.Message, StringComparison.OrdinalIgnoreCase);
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

    private static AgentWriterArtifactCompatibilityPolicy WriterCompatibilityPolicy(
        AgentWriterArtifactIdentity source,
        AgentWriterArtifactIdentity target,
        DateTimeOffset now,
        params string[] phases)
    {
        var phaseJson = string.Join(',', phases.Select(phase => $"\"{phase}\""));
        var json = $$"""
            {
              "schemaVersion":"{{AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion}}",
              "policyId":"00000000-0000-0000-0000-000000000092",
              "policySequence":1,
              "validFromUtc":"{{now.AddDays(-1):O}}",
              "validUntilUtc":"{{now.AddDays(1):O}}",
              "grants":[
                {
                  "source":{"schemaVersion":{{source.SchemaVersion}},"sha256":"{{source.Sha256}}"},
                  "target":{"schemaVersion":{{target.SchemaVersion}},"sha256":"{{target.Sha256}}"},
                  "phases":[{{phaseJson}}]
                }
              ],
              "limitations":[]
            }
            """;
        return WriterArtifactCompatibilityTrustTestFixture.Verify(json, target, now);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record Foundation(
        SqlServerActionJournalRepository Repository,
        ActionJournalLease JournalLease,
        AgentJournalExecutionLease Lease);
}



