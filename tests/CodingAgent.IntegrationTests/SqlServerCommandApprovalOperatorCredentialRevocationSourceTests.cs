using System.Data;
using System.Reflection;
using System.Text.Json;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerCommandApprovalOperatorCredentialRevocationSourceTests(
    SqlServerAgentJobStoreDatabase database)
{
    private const string CredentialId =
        "1111111111111111111111111111111111111111111111111111111111111111";
    private const string UnrelatedCredentialId =
        "2222222222222222222222222222222222222222222222222222222222222222";
    private const string ActorSha256 =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ConnectionString =
        "Server=127.0.0.1,1;Database=CodingAgent;User Id=operator;Password=x;Encrypt=false;Connect Timeout=1";

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_RejectsMissingConnectionString(string connectionString)
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            new SqlServerCommandApprovalOperatorCredentialRevocationSource(
                connectionString,
                CreateOptions()));

        Assert.Equal("connectionString", exception.ParamName);
        Assert.DoesNotContain("Password=x", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRevocationsAsync_RejectsCredentialCountsOutsideBound()
    {
        using var source = CreateSource();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            source.GetRevocationsAsync([], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            source.GetRevocationsAsync(
                Enumerable.Repeat(CredentialId, AgentCommandApprovalOperatorOptions.MaximumCredentialCount + 1)
                    .ToArray(),
                CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(InvalidCredentialIdSets))]
    public async Task GetRevocationsAsync_RejectsNonCanonicalOrDuplicateCredentialIds(
        string[] credentialIds)
    {
        using var source = CreateSource();

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            source.GetRevocationsAsync(credentialIds, CancellationToken.None));

        Assert.Equal("configuredCredentialIds", exception.ParamName);
    }

    [Fact]
    public void CreateCommand_UsesBoundedStoredProcedureContract()
    {
        var options = CreateOptions();
        options.QueryTimeoutSeconds = 17;
        using var source = new SqlServerCommandApprovalOperatorCredentialRevocationSource(
            ConnectionString,
            options);
        using var connection = new SqlConnection();
        using var command = InvokeCreateCommand(source, connection, [CredentialId, UnrelatedCredentialId]);

        Assert.Equal(CommandType.StoredProcedure, command.CommandType);
        Assert.Equal(
            "agent.GetAgentCommandApprovalOperatorCredentialRevocations",
            command.CommandText);
        Assert.Equal(17, command.CommandTimeout);
        Assert.Single(command.Parameters.Cast<SqlParameter>());
        var parameter = Assert.IsType<SqlParameter>(command.Parameters["@CredentialIdsJson"]);
        Assert.Equal(SqlDbType.NVarChar, parameter.SqlDbType);
        Assert.Equal(-1, parameter.Size);
        var json = Assert.IsType<string>(parameter.Value);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(
            [CredentialId, UnrelatedCredentialId],
            document.RootElement.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray());
    }

    [Fact]
    public async Task GetRevocationsAsync_PreservesPreCanceledTokenWithoutOpeningSqlConnection()
    {
        using var source = CreateSource();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.GetRevocationsAsync([CredentialId], cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task GetRevocationsAsync_AfterDisposeFailsBeforeDatabaseAccess()
    {
        var source = CreateSource();
        source.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            source.GetRevocationsAsync([CredentialId], CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task SqlLedger_QueryRevokeReplayConflictAndRollbackContractsFailClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        using var source = new SqlServerCommandApprovalOperatorCredentialRevocationSource(
            connectionString,
            CreateOptions());

        var empty = await source.GetRevocationsAsync([CredentialId], CancellationToken.None);
        Assert.Equal(TimeSpan.Zero, empty.ObservedAtUtc.Offset);
        Assert.Equal(0, empty.HighWatermark);
        Assert.Empty(empty.Revocations);

        var unrelated = await RevokeAsync(
            connectionString,
            UnrelatedCredentialId,
            "credential.compromised",
            ActorSha256);
        Assert.False(unrelated.AlreadyRevoked);

        var unrelatedOnly = await source.GetRevocationsAsync([CredentialId], CancellationToken.None);
        Assert.Equal(unrelated.Sequence, unrelatedOnly.HighWatermark);
        Assert.Empty(unrelatedOnly.Revocations);

        var revoked = await RevokeAsync(
            connectionString,
            CredentialId,
            "credential.compromised",
            ActorSha256);
        Assert.False(revoked.AlreadyRevoked);

        var snapshot = await source.GetRevocationsAsync([CredentialId], CancellationToken.None);
        Assert.Equal(revoked.Sequence, snapshot.HighWatermark);
        var item = Assert.Single(snapshot.Revocations);
        Assert.Equal(revoked.Sequence, item.Sequence);
        Assert.Equal(CredentialId, item.CredentialIdSha256);
        Assert.Equal(revoked.RevokedAtUtc, item.RevokedAtUtc);

        var replay = await RevokeAsync(
            connectionString,
            CredentialId,
            "credential.compromised",
            ActorSha256);
        Assert.True(replay.AlreadyRevoked);
        Assert.Equal(revoked.Sequence, replay.Sequence);
        Assert.Equal(revoked.RevokedAtUtc, replay.RevokedAtUtc);

        var conflict = await Assert.ThrowsAsync<SqlException>(() =>
            RevokeAsync(
                connectionString,
                CredentialId,
                "credential.retired",
                ActorSha256));
        Assert.Equal(51302, conflict.Number);

        var malformedQuery = await Assert.ThrowsAsync<SqlException>(() =>
            QueryRawAsync(connectionString, """{"credential":"not-an-array"}"""));
        Assert.Equal(51300, malformedQuery.Number);

        await ExecuteAsync(
            connectionString,
            "DELETE agent.AgentCommandApprovalOperatorCredentialRevocations " +
            "WHERE CredentialIdSha256 = @CredentialIdSha256;",
            new SqlParameter("@CredentialIdSha256", SqlDbType.Char, 64)
            {
                Value = CredentialId
            });

        await Assert.ThrowsAsync<CommandApprovalOperatorCredentialRevocationUnavailableException>(() =>
            source.GetRevocationsAsync([CredentialId], CancellationToken.None));
    }

    public static IEnumerable<object[]> InvalidCredentialIdSets()
    {
        yield return new object[] { new[] { new string('a', 63) } };
        yield return new object[] { new[] { new string('A', 64) } };
        yield return new object[] { new[] { new string('z', 64) } };
        yield return new object[] { new[] { CredentialId, CredentialId } };
    }

    private static SqlServerCommandApprovalOperatorCredentialRevocationSource CreateSource() =>
        new(ConnectionString, CreateOptions());

    private static AgentCommandApprovalOperatorOptions CreateOptions() => new()
    {
        QueryTimeoutSeconds = 5
    };

    private static SqlCommand InvokeCreateCommand(
        SqlServerCommandApprovalOperatorCredentialRevocationSource source,
        SqlConnection connection,
        IReadOnlyList<string> credentialIds)
    {
        var method = typeof(SqlServerCommandApprovalOperatorCredentialRevocationSource).GetMethod(
            "CreateCommand",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsType<SqlCommand>(method.Invoke(source, [connection, credentialIds]));
    }

    private static async Task<RevocationReceipt> RevokeAsync(
        string connectionString,
        string credentialIdSha256,
        string reasonCode,
        string revokedByActorSha256)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.RevokeAgentCommandApprovalOperatorCredential";
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@CredentialIdSha256", SqlDbType.VarChar, 128)
        {
            Value = credentialIdSha256
        });
        command.Parameters.Add(new SqlParameter("@ReasonCode", SqlDbType.VarChar, 128)
        {
            Value = reasonCode
        });
        command.Parameters.Add(new SqlParameter("@RevokedByActorSha256", SqlDbType.VarChar, 128)
        {
            Value = revokedByActorSha256
        });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new RevocationReceipt(
            reader.GetInt64(1),
            reader.GetDateTimeOffset(2),
            reader.GetBoolean(3));
        Assert.Equal((short)1, reader.GetInt16(0));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private static async Task QueryRawAsync(string connectionString, string payload)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.GetAgentCommandApprovalOperatorCredentialRevocations";
        command.CommandTimeout = 120;
        command.Parameters.Add(new SqlParameter("@CredentialIdsJson", SqlDbType.NVarChar, -1)
        {
            Value = payload
        });
        await command.ExecuteNonQueryAsync();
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

    private sealed record RevocationReceipt(
        long Sequence,
        DateTimeOffset RevokedAtUtc,
        bool AlreadyRevoked);
}
