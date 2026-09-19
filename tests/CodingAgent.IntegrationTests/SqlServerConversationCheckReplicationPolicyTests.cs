using System.Data;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerConversationCheckReplicationPolicyTests(SqlServerAgentJobStoreDatabase database)
{
    public static IEnumerable<object[]> Cases =>
    [
        ["ValidateResourceOwnerConstraintAsync", "CK_AgentConversationEntries_ResourceOwner", "915a5828fbe3ba04fdb7d3d4a36f5d4ad5b0bf8205e2aa22f6cb563e7c613752"],
        ["ValidateIdempotencyPairConstraintAsync", "CK_AgentConversationEntries_IdempotencyPair", "c7447069c4e824936964b61387bec6ee51f5b39f3de592c758c12a5eecefee3f"],
        ["ValidateIdempotencyHashConstraintAsync", "CK_AgentConversationEntries_IdempotencyHashFormats", "d0ca3be298d0c827019d2b84e8f7b3cb7c5c2d19dd7baaca603b5e11a236680f"]
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public void MetadataPolicy_ReadsReplicationBitAndRefusesExemption(string methodName, string constraint, string canonicalHash)
    {
        Assert.NotEmpty(constraint);
        Assert.NotEmpty(canonicalHash);
        var method = ReadMethod(ValidatorMethod(methodName));
        var query = Assert.Single(method.DescendantNodes().OfType<LiteralExpressionSyntax>(), literal =>
            literal.Token.ValueText.Contains("FROM sys.schemas AS s", StringComparison.Ordinal)).Token.ValueText;
        Assert.Contains("SELECT cc.is_disabled, cc.is_not_trusted, cc.definition, cc.is_not_for_replication",
            Regex.Replace(query, @"\s+", " "), StringComparison.Ordinal);
        var variable = Assert.Single(method.DescendantNodes().OfType<VariableDeclaratorSyntax>(), node => node.Identifier.ValueText == "isNotForReplication");
        Assert.Equal("bool?", Assert.IsType<VariableDeclarationSyntax>(variable.Parent).Type.ToString());
        Assert.True(variable.Initializer!.Value.IsKind(SyntaxKind.NullLiteralExpression));
        Assert.Single(method.DescendantNodes().OfType<AssignmentExpressionSyntax>(), assignment =>
            SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression("isNotForReplication = reader.GetBoolean(3)"), assignment));
        var guard = Assert.Single(method.DescendantNodes().OfType<IfStatementSyntax>(), statement =>
            SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression("isNotForReplication == true"), statement.Condition));
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement(
            "errors.Add($\"{objectName} must apply during replication\");"), guard.Statement));
        Assert.DoesNotContain("return", guard.Statement.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ExistingCanonicalTrustMissingAndDiagnosticPoliciesStayExact(string methodName, string constraint, string canonicalHash)
    {
        var wrapper = ReadMethod(methodName);
        var method = ReadMethod(ValidatorMethod(methodName));
        string canonical;
        var expected = methodName == "ValidateResourceOwnerConstraintAsync" ? "expectedConstraint" : "expectedDefinition";
        if (methodName == "ValidateResourceOwnerConstraintAsync")
        {
            canonical = StringConstant(Assert.Single(method.DescendantNodes().OfType<VariableDeclaratorSyntax>(), variable =>
                variable.Identifier.ValueText == expected).Initializer!.Value);
            Assert.Contains($"cc.name = N'{constraint}'", method.ToString(), StringComparison.Ordinal);
        }
        else
        {
            var call = Assert.IsType<InvocationExpressionSyntax>(wrapper.ExpressionBody!.Expression);
            Assert.Equal("ValidateCheckConstraintAsync", call.Expression.ToString());
            Assert.Equal(constraint, StringConstant(call.ArgumentList.Arguments[1].Expression));
            canonical = StringConstant(call.ArgumentList.Arguments[2].Expression);
            Assert.Contains("cc.name = @ConstraintName", method.ToString(), StringComparison.Ordinal);
            Assert.Contains("new SqlParameter(\"@ConstraintName\", SqlDbType.NVarChar, 128)", method.ToString(), StringComparison.Ordinal);
            Assert.Contains("Value = constraintName", method.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal(canonicalHash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))));
        foreach (var statement in new[] { "isDisabled = reader.GetBoolean(0)", "isUntrusted = reader.GetBoolean(1)", "definition = reader.GetString(2)" })
            Assert.Single(method.DescendantNodes().OfType<AssignmentExpressionSyntax>(), assignment =>
                SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression(statement), assignment));
        foreach (var (condition, statement) in new[]
        {
            ("isDisabled is null", "return [$\"missing {objectName}\"];"),
            ("isDisabled == true", "errors.Add($\"{objectName} must be enabled\");"),
            ("isUntrusted == true", "errors.Add($\"{objectName} must be trusted\");"),
            ($"SqlServerDefinitionNormalizer.Normalize(definition) != {expected}",
                $"errors.Add($\"{{objectName}} has an incompatible definition\" + SqlServerCheckDefinitionDiagnostic.Describe({expected}, SqlServerDefinitionNormalizer.Normalize(definition)));")
        })
        {
            var guard = Assert.Single(method.DescendantNodes().OfType<IfStatementSyntax>(), node =>
                SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression(condition), node.Condition));
            Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement(statement), guard.Statement));
        }
    }

    [Fact]
    public void Startup_AggregatesAllThreeValidatorsAndRefusesAnyError()
    {
        var startup = ReadMethod("ValidateSchemaAsync");
        foreach (var row in Cases)
            Assert.Single(startup.DescendantNodes().OfType<ExpressionStatementSyntax>(), statement =>
                SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement(
                    $"errors.AddRange(await {row[0]}(connection, cancellationToken));"), statement));
        var guard = Assert.Single(startup.DescendantNodes().OfType<IfStatementSyntax>(), statement =>
            SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression("errors.Count == 0"), statement.Condition));
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement("return;"), guard.Statement));
        var refusal = Assert.Single(startup.DescendantNodes().OfType<ThrowStatementSyntax>());
        Assert.Contains("new InvalidOperationException", refusal.ToString(), StringComparison.Ordinal);
        Assert.Contains("string.Join(\"; \", errors)", refusal.ToString(), StringComparison.Ordinal);
        Assert.Contains("await ValidateSchemaAsync(connection, cancellationToken)", ReadMethod("InitializeAsync").ToString(), StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ActualCatalog_ThreeReplicationExemptionsRefuseStartupAndRestoreCoupledTrustState()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var originalRows = await RowCountAsync(connection);
        foreach (var row in Cases)
        {
            var constraint = (string)row[1];
            var original = await CatalogAsync(connection, constraint);
            Assert.False(original.Disabled);
            Assert.False(original.Untrusted);
            Assert.False(original.ReplicationExempt);
            var baselineErrors = await DefinitionErrorsAsync(connection);
            var expectedError = $"CHECK_CONSTRAINT:AgentConversationEntries:{constraint} must apply during replication";
            var expectedTrustError = $"CHECK_CONSTRAINT:AgentConversationEntries:{constraint} must be trusted";
            Assert.DoesNotContain(expectedError, baselineErrors);
            Assert.DoesNotContain(expectedTrustError, baselineErrors);
            try
            {
                await ReplaceCheckAsync(connection, constraint, original.Definition, replicationExempt: true);
                // SQL Server couples NOT FOR REPLICATION with is_not_trusted=1 for checks;
                // startup must reject both violations and teardown must restore both bits.
                Assert.Equal(original with { Untrusted = true, ReplicationExempt = true },
                    await CatalogAsync(connection, constraint));
                var errors = await DefinitionErrorsAsync(connection);
                Assert.Single(errors, error => error == expectedError);
                Assert.Single(errors, error => error == expectedTrustError);
                // Preserve inherited definition mismatches; this is not fresh-schema startup acceptance.
                Assert.Equal(
                    baselineErrors.Concat([expectedError, expectedTrustError]).Order(StringComparer.Ordinal),
                    errors.Order(StringComparer.Ordinal));
                var memory = CreateMemory(connectionString);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => memory.InitializeAsync(CancellationToken.None));
                    Assert.StartsWith("SQL Server conversation schema is incompatible.", error.Message, StringComparison.Ordinal);
                    Assert.Contains(expectedError, error.Message, StringComparison.Ordinal);
                    Assert.Contains(expectedTrustError, error.Message, StringComparison.Ordinal);
                }
                Assert.Equal(originalRows, await RowCountAsync(connection));
            }
            finally
            {
                await ReplaceCheckAsync(connection, constraint, original.Definition, replicationExempt: false);
            }
            Assert.Equal(original, await CatalogAsync(connection, constraint));
            Assert.Equal(baselineErrors.Order(StringComparer.Ordinal), (await DefinitionErrorsAsync(connection)).Order(StringComparer.Ordinal));
            Assert.Equal(originalRows, await RowCountAsync(connection));
        }
    }

    private static SqlServerConversationMemory CreateMemory(string connectionString)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = connectionString
        }).Build();
        var options = new AgentConversationOptions();
        return new SqlServerConversationMemory(configuration, options,
            new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes), NullLogger<SqlServerConversationMemory>.Instance);
    }

    private static async Task<IReadOnlyList<string>> DefinitionErrorsAsync(SqlConnection connection)
    {
        var errors = new List<string>();
        foreach (var row in Cases)
        {
            var method = typeof(SqlServerConversationMemory).GetMethod((string)row[0], BindingFlags.NonPublic | BindingFlags.Static)!;
            errors.AddRange(await Assert.IsAssignableFrom<Task<IReadOnlyList<string>>>(method.Invoke(null, [connection, CancellationToken.None])));
        }
        return errors;
    }

    private static async Task<CheckCatalog> CatalogAsync(SqlConnection connection, string constraint)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = "SELECT cc.is_disabled, cc.is_not_trusted, cc.is_not_for_replication, cc.definition " +
            "FROM sys.check_constraints cc WHERE cc.parent_object_id = OBJECT_ID(N'agent.AgentConversationEntries') AND cc.name = @Name;";
        command.Parameters.Add(new SqlParameter("@Name", SqlDbType.NVarChar, 128) { Value = constraint });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new CheckCatalog(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetString(3));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private static async Task ReplaceCheckAsync(SqlConnection connection, string constraint, string definition, bool replicationExempt)
    {
        Assert.Contains(Cases, row => (string)row[1] == constraint);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        // Fixed test-owned identifiers and exact catalog text from this isolated database only.
        command.CommandText = $"ALTER TABLE agent.AgentConversationEntries DROP CONSTRAINT [{constraint}]; " +
            $"ALTER TABLE agent.AgentConversationEntries WITH CHECK ADD CONSTRAINT [{constraint}] CHECK " +
            (replicationExempt ? "NOT FOR REPLICATION " : "") + definition + "; " +
            $"ALTER TABLE agent.AgentConversationEntries WITH CHECK CHECK CONSTRAINT [{constraint}];";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> RowCountAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = "SELECT COUNT_BIG(*) FROM agent.AgentConversationEntries;";
        return Assert.IsType<long>(await command.ExecuteScalarAsync());
    }

    private static string ValidatorMethod(string method) => method == "ValidateResourceOwnerConstraintAsync" ? method : "ValidateCheckConstraintAsync";
    private static MethodDeclarationSyntax ReadMethod(string name)
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Conversations", "SqlServerConversationMemory.cs"));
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
