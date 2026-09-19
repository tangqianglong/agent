using System.Data;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerJobCheckReplicationPolicyTests(SqlServerAgentJobStoreDatabase database)
{
    public static IEnumerable<object[]> Cases =>
    [
        ["ValidateDatabaseObjectDefinitionsAsync", "CK_AgentJobs_IdempotencyPair", "36c038dbf65de6d13926235d68cf6931fe0bb1239c7d40c604c6292db04013b0"],
        ["ValidateResourceOwnerConstraintAsync", "CK_AgentJobs_ResourceOwner", "915a5828fbe3ba04fdb7d3d4a36f5d4ad5b0bf8205e2aa22f6cb563e7c613752"],
        ["ValidateRetryLineageConstraintAsync", "CK_AgentJobs_RetryLineage", "3e78f4e9a12baa113145588b0604a05c196e02d80164901565d5b4f08fb30835"],
        ["ValidateDeploymentRouteConstraintAsync", "CK_AgentJobs_DeploymentRouteIdentity", "533cd512673972fa3fa5b4a056f78b3df936219874e66c08b6f9ebca33f1674e"],
        ["ValidateNextAttemptConstraintAsync", "CK_AgentJobs_NextAttemptAt", "3553426b7a9d7855fab744f81447872918e9054b1b5eb0b54b79d815ab00c2cb"]
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public void MetadataPolicy_BindsReplicationBitAndRejectsExemption(string methodName, string constraint, string canonicalHash)
    {
        Assert.NotEmpty(canonicalHash);
        var method = ReadMethod(methodName);
        var query = Assert.Single(method.DescendantNodes().OfType<LiteralExpressionSyntax>(), literal =>
            literal.Token.ValueText.Contains($"cc.name = N'{constraint}'", StringComparison.Ordinal)).Token.ValueText;
        Assert.Contains("SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication",
            Regex.Replace(query, @"\s+", " "), StringComparison.Ordinal);
        var name = methodName == "ValidateDatabaseObjectDefinitionsAsync" ? "isConstraintNotForReplication" : "isNotForReplication";
        var variable = Assert.Single(method.DescendantNodes().OfType<VariableDeclaratorSyntax>(), node => node.Identifier.ValueText == name);
        Assert.Equal("bool?", Assert.IsType<VariableDeclarationSyntax>(variable.Parent).Type.ToString());
        Assert.True(variable.Initializer!.Value.IsKind(SyntaxKind.NullLiteralExpression));
        Assert.Single(method.DescendantNodes().OfType<AssignmentExpressionSyntax>(), assignment =>
            SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression($"{name} = reader.GetBoolean(3)"), assignment));
        var guard = Assert.Single(method.DescendantNodes().OfType<IfStatementSyntax>(), statement =>
            SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression($"{name} == true"), statement.Condition));
        var message = methodName == "ValidateDatabaseObjectDefinitionsAsync"
            ? $"\"CHECK_CONSTRAINT:AgentJobs:{constraint} must apply during replication\""
            : "$\"{objectName} must apply during replication\"";
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement($"errors.Add({message});"), guard.Statement));
        Assert.DoesNotContain("return", guard.Statement.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ExistingCanonicalDefinitionAndTrustPoliciesStayExact(string methodName, string constraint, string canonicalHash)
    {
        var method = ReadMethod(methodName);
        var expected = Assert.Single(method.DescendantNodes().OfType<VariableDeclaratorSyntax>(), variable =>
            variable.Identifier.ValueText == "expectedConstraint");
        var canonical = StringConstant(expected.Initializer!.Value);
        Assert.Equal(canonicalHash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));
        var definition = methodName == "ValidateDatabaseObjectDefinitionsAsync" ? "constraintDefinition" : "definition";
        Assert.Single(method.DescendantNodes().OfType<IfStatementSyntax>(), statement =>
            SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression($"SqlServerDefinitionNormalizer.Normalize({definition}) != expectedConstraint"), statement.Condition));
        foreach (var suffix in new[] { "Disabled", "Untrusted" })
        {
            var flag = methodName == "ValidateDatabaseObjectDefinitionsAsync" ? "isConstraint" + suffix : "is" + suffix;
            Assert.Single(method.DescendantNodes().OfType<IfStatementSyntax>(), statement =>
                SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression($"{flag} == true"), statement.Condition));
        }
        Assert.Contains($"cc.name = N'{constraint}'", method.ToString(), StringComparison.Ordinal);
        Assert.Single(method.DescendantNodes().OfType<AssignmentExpressionSyntax>(), assignment =>
            SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression($"{definition} = reader.GetString(2)"), assignment));
    }

    [Fact]
    public void Startup_RequiresAllFiveChecksAndDispatchesTheirValidation()
    {
        var required = Assert.IsAssignableFrom<IEnumerable<string>>(typeof(SqlServerAgentJobStore)
            .GetField("RequiredDatabaseObjects", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        var aggregate = ReadMethod("ValidateDatabaseObjectDefinitionsAsync").ToString();
        foreach (var row in Cases)
        {
            Assert.Contains("CHECK_CONSTRAINT:AgentJobs:" + (string)row[1], required);
            if ((string)row[0] != "ValidateDatabaseObjectDefinitionsAsync")
                Assert.Contains($"await {row[0]}(connection, errors, cancellationToken);", aggregate, StringComparison.Ordinal);
        }
        var startup = ReadMethod("ValidateSchemaAsync").ToString();
        Assert.Contains("await ValidateDatabaseObjectDefinitionsAsync(connection, cancellationToken)", startup, StringComparison.Ordinal);
        Assert.Contains("definitionErrors.Count == 0", startup, StringComparison.Ordinal);
        Assert.Contains(".Concat(definitionErrors)", startup, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ActualCatalog_AllFiveReplicationMutationsFailStartupAndRestoreCoupledTrustState()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var originalRowCount = await RowCountAsync(connection);
        foreach (var row in Cases)
        {
            var constraint = (string)row[1];
            var original = await CatalogAsync(connection, constraint);
            Assert.False(original.Disabled);
            Assert.False(original.Untrusted);
            Assert.False(original.ReplicationExempt);
            var baselineErrors = await DefinitionErrorsAsync(connection);
            var expectedError = $"CHECK_CONSTRAINT:AgentJobs:{constraint} must apply during replication";
            var expectedTrustError = $"CHECK_CONSTRAINT:AgentJobs:{constraint} must be trusted";
            Assert.DoesNotContain(expectedError, baselineErrors);
            Assert.DoesNotContain(expectedTrustError, baselineErrors);
            try
            {
                await ReplaceCheckAsync(connection, constraint, original.Definition, replicationExempt: true);
                // SQL Server marks NOT FOR REPLICATION check constraints untrusted even after
                // WITH CHECK CHECK; fail closed on both coupled catalog violations.
                Assert.Equal(original with { Untrusted = true, ReplicationExempt = true },
                    await CatalogAsync(connection, constraint));
                var mutatedErrors = await DefinitionErrorsAsync(connection);
                Assert.Single(mutatedErrors, error => error == expectedError);
                Assert.Single(mutatedErrors, error => error == expectedTrustError);
                // Preserve all preexisting definition errors; this delta is not fresh-schema acceptance.
                Assert.Equal(
                    baselineErrors.Concat([expectedError, expectedTrustError]).Order(StringComparer.Ordinal),
                    mutatedErrors.Order(StringComparer.Ordinal));
                var store = CreateStore(connectionString);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.InitializeAsync(CancellationToken.None));
                    Assert.StartsWith("SQL Server agent job schema is incompatible.", error.Message, StringComparison.Ordinal);
                    Assert.Contains(expectedError, error.Message, StringComparison.Ordinal);
                    Assert.Contains(expectedTrustError, error.Message, StringComparison.Ordinal);
                }
                Assert.Equal(originalRowCount, await RowCountAsync(connection));
            }
            finally
            {
                await ReplaceCheckAsync(connection, constraint, original.Definition, replicationExempt: false);
            }
            Assert.Equal(original, await CatalogAsync(connection, constraint));
            Assert.Equal(baselineErrors.Order(StringComparer.Ordinal), (await DefinitionErrorsAsync(connection)).Order(StringComparer.Ordinal));
            Assert.Equal(originalRowCount, await RowCountAsync(connection));
        }
    }

    private static SqlServerAgentJobStore CreateStore(string connectionString)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = connectionString,
            ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
        }).Build();
        var legacy = new FileAgentJobStore(Path.Combine(Path.GetTempPath(), "CodingAgent", "replication-policy", Guid.NewGuid().ToString("N")),
            NullLogger<FileAgentJobStore>.Instance);
        return new SqlServerAgentJobStore(configuration, legacy, NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentDeploymentRouteIdentity(AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion, new string('a', 64)), new AgentJobOptions());
    }

    private static async Task<IReadOnlyList<string>> DefinitionErrorsAsync(SqlConnection connection)
    {
        var method = typeof(SqlServerAgentJobStore).GetMethod("ValidateDatabaseObjectDefinitionsAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        return await Assert.IsAssignableFrom<Task<IReadOnlyList<string>>>(method.Invoke(null, [connection, CancellationToken.None]));
    }

    private static async Task<CheckCatalog> CatalogAsync(SqlConnection connection, string name)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = "SELECT is_disabled, is_not_trusted, is_not_for_replication, definition FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'agent.AgentJobs') AND name = @Name;";
        command.Parameters.Add(new SqlParameter("@Name", SqlDbType.NVarChar, 128) { Value = name });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new CheckCatalog(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetString(3));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private static async Task ReplaceCheckAsync(SqlConnection connection, string name, string definition, bool replicationExempt)
    {
        Assert.Contains(Cases, row => (string)row[1] == name);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        // Only fixed test-owned names and the exact catalog definition from this isolated database.
        command.CommandText = $"ALTER TABLE agent.AgentJobs DROP CONSTRAINT [{name}]; " +
            $"ALTER TABLE agent.AgentJobs WITH CHECK ADD CONSTRAINT [{name}] CHECK " +
            (replicationExempt ? "NOT FOR REPLICATION " : "") + definition + "; " +
            $"ALTER TABLE agent.AgentJobs WITH CHECK CHECK CONSTRAINT [{name}];";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> RowCountAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = "SELECT COUNT_BIG(*) FROM agent.AgentJobs;";
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    private static MethodDeclarationSyntax ReadMethod(string name)
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Jobs", "SqlServerAgentJobStore.cs"));
        return Assert.Single(CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.ValueText == name);
    }

    private static string StringConstant(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal => Assert.IsType<string>(literal.Token.Value),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) => StringConstant(binary.Left) + StringConstant(binary.Right),
        _ => throw new InvalidOperationException("Unexpected canonical constant expression.")
    };

    private sealed record CheckCatalog(bool Disabled, bool Untrusted, bool ReplicationExempt, string Definition);
}
