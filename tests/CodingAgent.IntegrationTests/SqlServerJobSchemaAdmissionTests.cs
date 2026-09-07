using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerJobSchemaAdmissionTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void SchemaAdmission_OnlyDispatchesDefinitionQueriesForCompatibleColumns()
    {
        var method = ReadSchemaValidation();
        var definitions = Assert.Single(method.DescendantNodes().OfType<VariableDeclaratorSyntax>(),
            variable => variable.Identifier.ValueText == "definitionErrors");
        var guard = Assert.IsType<ConditionalExpressionSyntax>(definitions.Initializer!.Value);
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression("columnErrors.Count == 0"), guard.Condition));
        Assert.True(SyntaxFactory.AreEquivalent(
            SyntaxFactory.ParseExpression("await ValidateDatabaseObjectDefinitionsAsync(connection, cancellationToken)"),
            guard.WhenTrue));
        Assert.Empty(Assert.IsType<CollectionExpressionSyntax>(guard.WhenFalse).Elements);
        Assert.Single(method.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            call => call.Expression.ToString() == "ValidateDatabaseObjectDefinitionsAsync");
    }

    [Fact]
    public void SchemaAdmission_StillRejectsEveryCollectedIncompatibility()
    {
        var method = ReadSchemaValidation();
        var success = Assert.Single(method.DescendantNodes().OfType<IfStatementSyntax>(),
            statement => statement.Statement is ReturnStatementSyntax);
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression(
            "columnErrors.Count == 0 && missingObjects.Length == 0 && definitionErrors.Count == 0"), success.Condition));
        var details = Assert.Single(method.DescendantNodes().OfType<VariableDeclaratorSyntax>(),
            variable => variable.Identifier.ValueText == "details");
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression(
            "columnErrors.Concat(missingObjects.Select(item => $\"missing {item}\")).Concat(definitionErrors).ToArray()"),
            details.Initializer!.Value));
        var rejection = Assert.Single(method.DescendantNodes().OfType<ThrowStatementSyntax>());
        var exception = Assert.IsType<ObjectCreationExpressionSyntax>(rejection.Expression);
        Assert.Equal("InvalidOperationException", exception.Type.ToString());
        Assert.Contains("Apply docs/sql-server-schema.sql before startup.", exception.ToString(), StringComparison.Ordinal);
        Assert.IsType<ThrowStatementSyntax>(method.Body!.Statements.Last());
    }

    [SqlServerConfiguredTheory]
    [InlineData("missing-schema", "missing agent.AgentJobs.JobId")]
    [InlineData("legacy", "missing agent.AgentJobs.LeaseOwner")]
    [InlineData("wrong-parent-type", "agent.AgentJobs.ParentJobId expected uniqueidentifier NULL, actual int NULL")]
    public async Task Initialize_ReportsColumnContractBeforeDataQueries(string shape, string expectedError)
    {
        database.RequireAvailable();
        var script = shape switch
        {
            "missing-schema" => string.Empty,
            "legacy" => """
                CREATE SCHEMA agent AUTHORIZATION dbo;
                GO
                CREATE TABLE agent.AgentJobs
                (
                    JobId uniqueidentifier NOT NULL PRIMARY KEY,
                    Payload nvarchar(max) NOT NULL,
                    UpdatedAt datetimeoffset(7) NOT NULL
                );
                """,
            "wrong-parent-type" => """
                CREATE SCHEMA agent AUTHORIZATION dbo;
                GO
                CREATE TABLE agent.AgentJobs
                (
                    JobId uniqueidentifier NOT NULL PRIMARY KEY,
                    ParentJobId int NULL,
                    TenantIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    PrincipalIdSha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    Status tinyint NOT NULL,
                    Payload nvarchar(max) NOT NULL,
                    UpdatedAt datetimeoffset(7) NOT NULL
                );
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var connectionString = await database.CreateDatabaseAsync(script);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = connectionString,
            ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
        }).Build();
        var legacyPath = Path.Combine(Path.GetTempPath(), "CodingAgent", "schema-admission", Guid.NewGuid().ToString("N"));
        var legacy = new FileAgentJobStore(legacyPath, NullLogger<FileAgentJobStore>.Instance);
        var store = new SqlServerAgentJobStore(configuration, legacy, NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentDeploymentRouteIdentity(AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion, new string('a', 64)),
            new AgentJobOptions());

        // Repeat the real startup attempt: incompatible metadata must never be accepted or auto-migrated.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.InitializeAsync(CancellationToken.None));
            Assert.StartsWith("SQL Server agent job schema is incompatible.", error.Message, StringComparison.Ordinal);
            Assert.Contains("Apply docs/sql-server-schema.sql before startup.", error.Message, StringComparison.Ordinal);
            Assert.Contains(expectedError, error.Message, StringComparison.Ordinal);
            Assert.Contains("missing INDEX:AgentJobs:IX_AgentJobs_Claim", error.Message, StringComparison.Ordinal);
        }
    }

    private static MethodDeclarationSyntax ReadSchemaValidation()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Jobs", "SqlServerAgentJobStore.cs"));
        var tree = CSharpSyntaxTree.ParseText(source);
        return Assert.Single(tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.ValueText == "ValidateSchemaAsync");
    }
}
