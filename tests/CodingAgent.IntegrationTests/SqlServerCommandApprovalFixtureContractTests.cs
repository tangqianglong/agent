using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerDurableCommandApprovalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FixtureCommand_CreateMatchesMandatorySqlSignatureAndExplicitProject(bool explicitExpiry)
    {
        var lease = SqlServerApprovalFixtureContractAssertions.CreateLease();
        var definition = CreateDefinition(lease.RunAttemptId, "fixture-command-create");
        var binding = CreateBinding(definition);
        var approvalId = Guid.NewGuid();
        var before = DateTimeOffset.UtcNow;
        DateTimeOffset? expiry = explicitExpiry ? before.AddMinutes(1) : null;
        using var command = BuildCreateApprovalCommand(lease, definition, approvalId, binding, expiry);

        SqlServerApprovalFixtureContractAssertions.AssertSignature(command);
        SqlServerApprovalFixtureContractAssertions.AssertProject(command, "test:sqlserver-durable-command-approval");
        SqlServerApprovalFixtureContractAssertions.AssertExecution(command, lease, definition);
        Assert.Equal(approvalId, command.Parameters["@ApprovalId"].Value);
        Assert.Equal(binding.OperationInputHash, command.Parameters["@OperationInputHash"].Value);
        Assert.Equal(binding.ToolArtifactSha256, command.Parameters["@ToolArtifactSha256"].Value);
        Assert.Equal(new string('a', 64), command.Parameters["@ActorSha256"].Value);
        var actualExpiry = Assert.IsType<DateTimeOffset>(command.Parameters["@ExpiresAt"].Value);
        if (expiry.HasValue)
            Assert.Equal(expiry.Value, actualExpiry);
        else
            Assert.InRange(actualExpiry, before.AddMinutes(2), DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.Null(command.Connection);
        Assert.Null(command.Transaction);
    }

    [Theory]
    [InlineData(DurableCommandApprovalStatus.Granted)]
    [InlineData(DurableCommandApprovalStatus.Denied)]
    public void FixtureCommand_DecisionMatchesMandatorySqlSignatureAndBoundAuthorization(
        DurableCommandApprovalStatus status)
    {
        var lease = SqlServerApprovalFixtureContractAssertions.CreateLease();
        var definition = CreateDefinition(lease.RunAttemptId, "fixture-command-decision");
        var approvalId = Guid.NewGuid();
        var updatedAt = DateTimeOffset.UtcNow;
        using var command = BuildDecisionApprovalCommand(lease, definition, approvalId, updatedAt, status);

        SqlServerApprovalFixtureContractAssertions.AssertSignature(command);
        SqlServerApprovalFixtureContractAssertions.AssertProject(command, "test:sqlserver-durable-command-approval");
        SqlServerApprovalFixtureContractAssertions.AssertAuthorization(command, DecisionActorSha256);
        SqlServerApprovalFixtureContractAssertions.AssertExecution(command, lease, definition, includeLease: false);
        Assert.Equal(approvalId, command.Parameters["@ApprovalId"].Value);
        Assert.Equal(updatedAt, command.Parameters["@ExpectedUpdatedAt"].Value);
        Assert.Equal((byte)status, command.Parameters["@DecisionStatus"].Value);
        Assert.Equal(status == DurableCommandApprovalStatus.Granted ? "approval.test.granted" : "approval.test.denied",
            command.Parameters["@DecisionReasonCode"].Value);
        Assert.Equal(DecisionActorSha256, command.Parameters["@ActorSha256"].Value);
        Assert.Equal(DecisionIdempotencyKeySha256, command.Parameters["@IdempotencyKeySha256"].Value);
        Assert.Equal(DecisionTicketSha256, command.Parameters["@TicketSha256"].Value);
        Assert.Null(command.Connection);
    }
}

public sealed partial class SqlServerActionJournalSchemaValidatorTests
{
    [Fact]
    public void FixtureCommand_CreateMatchesMandatorySqlSignatureAndExplicitProject()
    {
        var operation = CreateFixtureContractOperation();
        var approvalId = Guid.NewGuid();
        var expiry = DateTimeOffset.UtcNow.AddMinutes(3);
        using var command = BuildCreateApprovalCommand(operation, approvalId, expiry);

        SqlServerApprovalFixtureContractAssertions.AssertSignature(command);
        SqlServerApprovalFixtureContractAssertions.AssertProject(command, "test:sqlserver-action-journal-schema");
        SqlServerApprovalFixtureContractAssertions.AssertExecution(command, operation.Lease, operation.Definition);
        Assert.Equal(approvalId, command.Parameters["@ApprovalId"].Value);
        Assert.Equal(expiry, command.Parameters["@ExpiresAt"].Value);
        Assert.Equal(operation.Contract.EnvironmentSha256, command.Parameters["@ExecutionEnvironmentSha256"].Value);
        Assert.Equal(operation.Definition.InputHash, command.Parameters["@OperationInputHash"].Value);
        Assert.Equal(120, command.CommandTimeout);
        Assert.Null(command.Connection);
    }

    [Theory]
    [InlineData((byte)1, '1')]
    [InlineData((byte)2, '4')]
    public void FixtureCommand_DecisionMatchesMandatorySqlSignatureAndActorSpecificAuthorization(byte status, char actor)
    {
        var operation = CreateFixtureContractOperation();
        var pending = new ApprovalTransitionResult(Guid.NewGuid(), 0, DateTimeOffset.UtcNow, false);
        var actorHash = new string(actor, 64);
        using var command = BuildDecisionApprovalCommand(
            operation, pending, status, "approval.fixture.decision", actorHash, new string('8', 64), null);

        SqlServerApprovalFixtureContractAssertions.AssertSignature(command);
        SqlServerApprovalFixtureContractAssertions.AssertProject(command, "test:sqlserver-action-journal-schema");
        SqlServerApprovalFixtureContractAssertions.AssertAuthorization(command, actorHash);
        SqlServerApprovalFixtureContractAssertions.AssertExecution(command, operation.Lease, operation.Definition, includeLease: false);
        Assert.Equal(pending.ApprovalId, command.Parameters["@ApprovalId"].Value);
        Assert.Equal(pending.UpdatedAt, command.Parameters["@ExpectedUpdatedAt"].Value);
        Assert.Equal(status, command.Parameters["@DecisionStatus"].Value);
        Assert.Equal(actorHash, command.Parameters["@ActorSha256"].Value);
        Assert.Equal(new string('8', 64), command.Parameters["@IdempotencyKeySha256"].Value);
        Assert.Same(DBNull.Value, command.Parameters["@TicketSha256"].Value);
        Assert.Equal(120, command.CommandTimeout);
        Assert.Null(command.Connection);
    }

    [Theory]
    [InlineData("ActorSha256", null)]
    [InlineData("OperationInputHash", "")]
    [InlineData("CommandFingerprintSha256", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa0")]
    [InlineData("TicketSha256", null)]
    public void FixtureCommand_CreatePreservesNegativeDigestOverridesForSqlRejection(string name, string? value)
    {
        using var command = BuildCreateApprovalCommand(
            CreateFixtureContractOperation(), digestOverrides: new Dictionary<string, string?> { [name] = value });
        var parameter = command.Parameters["@" + name];
        Assert.Equal(value is null ? DBNull.Value : value, parameter.Value);
        Assert.Equal(SqlDbType.VarChar, parameter.SqlDbType);
        Assert.Equal(128, parameter.Size);
    }

    [Fact]
    public void FixtureCommand_CreatePreservesCrossNodeAndStaleFenceOverridesForSqlRejection()
    {
        var operation = CreateFixtureContractOperation();
        var otherNode = Guid.NewGuid();
        using var command = BuildCreateApprovalCommand(operation, fencingToken: -1, nodeExecutionId: otherNode);
        Assert.Equal(otherNode, command.Parameters["@NodeExecutionId"].Value);
        Assert.Equal(-1L, command.Parameters["@FencingToken"].Value);
        Assert.Equal(operation.Lease.JobId, command.Parameters["@JobId"].Value);
        Assert.Equal(operation.Definition.OperationId, command.Parameters["@OperationId"].Value);
    }

    [Theory]
    [InlineData("agent.ExpireAgentCommandApprovalRequest", false)]
    [InlineData("agent.ConsumeAgentCommandApprovalForDispatch", true)]
    [InlineData("agent.LoadAgentCommandApprovalForDispatch", true)]
    [InlineData("agent.AssertNoAgentCommandApprovalForDispatch", true)]
    public void FixtureCommand_UnchangedExecutionScopeDoesNotLeakOperatorOnlyParameters(string procedure, bool includeLease)
    {
        var operation = CreateFixtureContractOperation();
        using var command = new SqlCommand { CommandText = procedure, CommandType = CommandType.StoredProcedure };
        AddApprovalExecutionScope(command, operation, includeLease: includeLease);
        SqlServerApprovalFixtureContractAssertions.AssertExecution(command, operation.Lease, operation.Definition, includeLease);
        Assert.Equal(includeLease ? 7 : 5, command.Parameters.Count);
        Assert.False(command.Parameters.Contains("@ProjectScopeSchemaVersion"));
        Assert.False(command.Parameters.Contains("@ProjectScopeSha256"));
        Assert.False(command.Parameters.Contains("@DecisionAuthorizationSha256"));
    }

    private static ApprovalOperation CreateFixtureContractOperation()
    {
        // Construction only: this deliberately non-routable fixture never opens a connection.
        const string connectionString = "Server=fixture.invalid;Database=fixture;Integrated Security=true";
        var lease = SqlServerApprovalFixtureContractAssertions.CreateLease();
        var journalLease = new ActionJournalLease(
            lease.JobId, lease.LeaseOwner, lease.FencingToken, lease.WorkerVersion, lease.OrchestratorVersion);
        var context = new ApprovalContext(
            connectionString,
            new SqlServerDurableOperationStore(connectionString, TestWriterArtifactIdentity.Identity),
            new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity),
            journalLease, lease);
        var contract = CreateCommandExecutionContract();
        return new ApprovalOperation(context, CreateCommandDefinition(lease.RunAttemptId, "fixture-command", contract), contract);
    }
}

internal static class SqlServerApprovalFixtureContractAssertions
{
    internal static AgentJournalExecutionLease CreateLease() => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "fixture-worker", 7, "worker/v1", "orchestrator/v1", 1);

    internal static void AssertSignature(SqlCommand command)
    {
        Assert.Equal(CommandType.StoredProcedure, command.CommandType);
        var schema = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var declaration = Regex.Match(schema,
            @"CREATE OR ALTER PROCEDURE " + Regex.Escape(command.CommandText) + @"\r?\n(?<parameters>.*?)\r?\nAS\r?\n",
            RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        Assert.True(declaration.Success);
        var parameters = Regex.Matches(declaration.Groups["parameters"].Value,
            @"^\s*(?<name>@\w+)\s+(?<type>\w+)(?:\((?<size>\d+)\))?",
            RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        Assert.NotEmpty(parameters);
        Assert.Equal(parameters.Select(p => p.Groups["name"].Value).Order(StringComparer.Ordinal),
            command.Parameters.Cast<SqlParameter>().Select(p => p.ParameterName).Order(StringComparer.Ordinal));
        foreach (Match expected in parameters)
        {
            var actual = command.Parameters[expected.Groups["name"].Value];
            Assert.Equal(Enum.Parse<SqlDbType>(expected.Groups["type"].Value, ignoreCase: true), actual.SqlDbType);
            Assert.Equal(ParameterDirection.Input, actual.Direction);
            if (actual.SqlDbType is SqlDbType.VarChar or SqlDbType.NVarChar)
                Assert.Equal(int.Parse(expected.Groups["size"].Value, System.Globalization.CultureInfo.InvariantCulture), actual.Size);
        }
    }

    internal static void AssertProject(SqlCommand command, string sourceIdentity)
    {
        Assert.Equal((short)1, command.Parameters["@ProjectScopeSchemaVersion"].Value);
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("explicit\0" + sourceIdentity))).ToLowerInvariant();
        Assert.Equal(expected, command.Parameters["@ProjectScopeSha256"].Value);
    }

    internal static void AssertAuthorization(SqlCommand command, string actorHash)
    {
        var scope = Assert.IsType<string>(command.Parameters["@ProjectScopeSha256"].Value);
        // Independent known protocol preimage; do not compute the expectation with the fixture's helper.
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(
            "command-approval-operator-authorization/v1\0" + actorHash + "\0" + "3" + "\0" + scope))).ToLowerInvariant();
        Assert.Equal(expected, command.Parameters["@DecisionAuthorizationSha256"].Value);
    }

    internal static void AssertExecution(
        SqlCommand command, AgentJournalExecutionLease lease, DurableOperationDefinition definition, bool includeLease = true)
    {
        Assert.Equal(lease.JobId, command.Parameters["@JobId"].Value);
        Assert.Equal(lease.RunId, command.Parameters["@RunId"].Value);
        Assert.Equal(lease.RunAttemptId, command.Parameters["@RunAttemptId"].Value);
        Assert.Equal(definition.NodeExecutionId, command.Parameters["@NodeExecutionId"].Value);
        Assert.Equal(definition.OperationId, command.Parameters["@OperationId"].Value);
        Assert.Equal(includeLease, command.Parameters.Contains("@LeaseOwner"));
        Assert.Equal(includeLease, command.Parameters.Contains("@FencingToken"));
        if (includeLease)
        {
            Assert.Equal(lease.LeaseOwner, command.Parameters["@LeaseOwner"].Value);
            Assert.Equal(lease.FencingToken, command.Parameters["@FencingToken"].Value);
        }
    }
}
