using System.Data;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Domain.Models;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerOwnedJobSeedTests(SqlServerAgentJobStoreDatabase database)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Command_PreservesSeedSemanticsAndBindsExplicitOwner(bool explicitDuration, bool localOwner)
    {
        var lease = Lease("worker']; DROP TABLE agent.AgentJobs;--");
        var owner = localOwner ? AgentResourceOwner.LocalDevelopment : Owner('a', 'b');
        using var command = SqlServerOwnedJobSeed.CreateCommand(
            lease, owner, explicitDuration ? 60 : 120, explicitDuration ? TimeSpan.FromMilliseconds(1234) : null);

        Assert.Null(command.Connection);
        Assert.Equal(explicitDuration ? 60 : 120, command.CommandTimeout);
        Assert.Equal(CommandType.Text, command.CommandType);
        Assert.Equal(explicitDuration ? 6 : 5, command.Parameters.Count);
        AssertParameter(command, "@JobId", SqlDbType.UniqueIdentifier, 0, lease.JobId);
        AssertParameter(command, "@TenantIdSha256", SqlDbType.Char, 64, owner.TenantIdSha256);
        AssertParameter(command, "@PrincipalIdSha256", SqlDbType.Char, 64, owner.PrincipalIdSha256);
        AssertParameter(command, "@LeaseOwner", SqlDbType.NVarChar, 200, lease.LeaseOwner);
        AssertParameter(command, "@FencingToken", SqlDbType.BigInt, 0, lease.FencingToken);
        if (explicitDuration)
            AssertParameter(command, "@LeaseMilliseconds", SqlDbType.Int, 0, 1234);
        var expiry = explicitDuration
            ? "DATEADD(millisecond, @LeaseMilliseconds, SYSUTCDATETIME())"
            : "DATEADD(minute, 5, SYSUTCDATETIME())";
        Assert.Equal(Compact($$"""
            INSERT agent.AgentJobs
            (
                JobId, TenantIdSha256, PrincipalIdSha256,
                Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                LeaseOwner, LeaseExpiresAt, FencingToken, IdempotencyKeyHash, IdempotencyRequestHash
            )
            VALUES
            (
                @JobId, @TenantIdSha256, @PrincipalIdSha256,
                1, N'{"attempt":1}', SYSUTCDATETIME(), SYSUTCDATETIME(), 0,
                @LeaseOwner, {{expiry}}, @FencingToken, NULL, NULL
            );
            """), Compact(command.CommandText));
        foreach (var value in new[] { lease.LeaseOwner, owner.TenantIdSha256, owner.PrincipalIdSha256 })
            Assert.DoesNotContain(value, command.CommandText, StringComparison.Ordinal);
    }

    [Fact]
    public void Commands_DoNotShareParametersOrSubstituteAnotherOwner()
    {
        using var first = SqlServerOwnedJobSeed.CreateCommand(Lease("first"), Owner('a', 'b'), 60);
        using var second = SqlServerOwnedJobSeed.CreateCommand(Lease("second"), Owner('c', 'd'), 120);
        Assert.NotSame(first.Parameters["@TenantIdSha256"], second.Parameters["@TenantIdSha256"]);
        first.Parameters["@TenantIdSha256"].Value = new string('e', 64);
        Assert.Equal(new string('c', 64), second.Parameters["@TenantIdSha256"].Value);
        Assert.Equal(new string('d', 64), second.Parameters["@PrincipalIdSha256"].Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Command_RejectsMissingRequiredIdentityBeforeConnectionOpen(bool missingLease)
    {
        var lease = missingLease ? null! : Lease("worker");
        var owner = missingLease ? Owner('a', 'b') : null!;
        var error = Assert.Throws<ArgumentNullException>(() => SqlServerOwnedJobSeed.CreateCommand(lease, owner, 60));
        Assert.Equal(missingLease ? "lease" : "owner", error.ParamName);
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            SqlServerOwnedJobSeed.InsertLeasedJobAsync("not a connection string", lease, owner, 60));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Command_RejectsUnrepresentableDuration(bool positive)
    {
        var duration = TimeSpan.FromMilliseconds(positive ? (long)int.MaxValue + 1 : (long)int.MinValue - 1);
        Assert.Throws<OverflowException>(() => SqlServerOwnedJobSeed.CreateCommand(Lease("worker"), Owner('a', 'b'), 60, duration));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Command_RejectsUnboundedOrNegativeTimeoutBeforeConnectionOpen(int timeout)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            SqlServerOwnedJobSeed.CreateCommand(Lease("worker"), Owner('a', 'b'), timeout));
        Assert.Equal("commandTimeoutSeconds", error.ParamName);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            SqlServerOwnedJobSeed.InsertLeasedJobAsync("not a connection string", Lease("worker"), Owner('a', 'b'), timeout));
    }

    [Theory]
    [InlineData(nameof(SqlServerActionJournalTests), true)]
    [InlineData(nameof(SqlServerDurableOperationStoreTests), false)]
    [InlineData(nameof(SqlServerLlmOperationStoreTests), true)]
    public void Fixtures_UseExplicitOwnedSeedWithoutChangingLeaseArguments(string className, bool explicitDuration)
    {
        var path = RepositoryTestPaths.GetRepositoryFile("tests", "CodingAgent.IntegrationTests", className + ".cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var type = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(), node => node.Identifier.ValueText == className);
        var method = Assert.Single(type.Members.OfType<MethodDeclarationSyntax>(), node => node.Identifier.ValueText == "InsertLeasedJobAsync");
        var call = Assert.IsType<InvocationExpressionSyntax>(method.ExpressionBody!.Expression);
        Assert.Equal("SqlServerOwnedJobSeed.InsertLeasedJobAsync", call.Expression.ToString());
        string[] expected = explicitDuration
            ? ["connectionString", "lease", "AgentResourceOwner.LocalDevelopment", "60", "leaseDuration"]
            : ["connectionString", "lease", "AgentResourceOwner.LocalDevelopment", "120"];
        Assert.Equal(expected, call.ArgumentList.Arguments.Select(argument => argument.Expression.ToString()));
    }

    [SqlServerConfiguredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Seed_RoundTripsExplicitOwnerAndPreservesNotNullEnforcement(bool explicitDuration)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var lease = Lease("owned-seed-worker");
        var owner = Owner('a', 'b');
        var duration = explicitDuration ? TimeSpan.FromMilliseconds(1234) : (TimeSpan?)null;
        await SqlServerOwnedJobSeed.InsertLeasedJobAsync(connectionString, lease, owner, explicitDuration ? 60 : 120, duration);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = """
                SELECT TenantIdSha256, PrincipalIdSha256, Status, Payload, CancellationRequested,
                       LeaseOwner, FencingToken, DATEDIFF_BIG(millisecond, CreatedAt, LeaseExpiresAt),
                       IdempotencyKeyHash, IdempotencyRequestHash
                FROM agent.AgentJobs WHERE JobId = @JobId;
                """;
            read.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(owner.TenantIdSha256, reader.GetString(0));
            Assert.Equal(owner.PrincipalIdSha256, reader.GetString(1));
            Assert.Equal((byte)1, reader.GetByte(2));
            Assert.Equal("{\"attempt\":1}", reader.GetString(3));
            Assert.False(reader.GetBoolean(4));
            Assert.Equal(lease.LeaseOwner, reader.GetString(5));
            Assert.Equal(lease.FencingToken, reader.GetInt64(6));
            var expectedMilliseconds = explicitDuration ? 1234L : 300000L;
            Assert.InRange(reader.GetInt64(7), expectedMilliseconds - 100, expectedMilliseconds + 100);
            Assert.True(reader.IsDBNull(8));
            Assert.True(reader.IsDBNull(9));
            Assert.False(await reader.ReadAsync());
        }
        foreach (var parameter in new[] { "@TenantIdSha256", "@PrincipalIdSha256" })
        {
            var rejected = Lease("null-owner-mutation");
            await using var invalid = SqlServerOwnedJobSeed.CreateCommand(rejected, owner, explicitDuration ? 60 : 120, duration);
            invalid.Connection = connection;
            invalid.Parameters[parameter].Value = DBNull.Value;
            var error = await Assert.ThrowsAsync<SqlException>(() => invalid.ExecuteNonQueryAsync());
            Assert.Equal(515, error.Number);
            await using var verify = connection.CreateCommand();
            verify.CommandText = "SELECT COUNT(*) FROM agent.AgentJobs WHERE JobId = @JobId;";
            verify.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = rejected.JobId });
            Assert.Equal(0, Assert.IsType<int>(await verify.ExecuteScalarAsync()));
        }
    }

    private static ActionJournalLease Lease(string worker) => new(Guid.NewGuid(), worker, 7, "worker/v1", "orchestrator/v1");
    private static AgentResourceOwner Owner(char tenant, char principal) => new(new string(tenant, 64), new string(principal, 64));
    private static string Compact(string sql) => Regex.Replace(sql, @"\s+", " ").Trim();

    private static void AssertParameter(SqlCommand command, string name, SqlDbType type, int size, object value)
    {
        var parameter = command.Parameters[name];
        Assert.Equal(type, parameter.SqlDbType);
        Assert.Equal(size, parameter.Size);
        Assert.Equal(ParameterDirection.Input, parameter.Direction);
        Assert.Equal(value, parameter.Value);
    }
}
