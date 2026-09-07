using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Journal;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerTriggerMismatchDiagnosticTests(SqlServerAgentJobStoreDatabase database)
{
    private const string TriggerName = "TR_AgentRunAttempts_EnforceLlmDispatchDeadline";
    private const char Separator = '\u001f';
    private static readonly Type Validator = typeof(SqlServerActionJournalRepository).Assembly.GetType(
        "CodingAgent.Api.Journal.SqlServerActionJournalSchemaValidator", throwOnError: true)!;

    [Fact]
    public void Diagnostic_IsBoundToUnchangedOrdinalCanonicalRejection()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src", "CodingAgent.Api", "Journal", "SqlServerActionJournalSchemaValidator.cs"));
        var method = Assert.Single(CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>(), m => m.Identifier.ValueText == "ValidateTriggersAsync");
        var call = Assert.Single(method.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            c => c.Expression.ToString() == "CreateTriggerDefinitionMismatchMessage");
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression(
            "CreateTriggerDefinitionMismatchMessage(expected.Name, " +
            "NormalizeSqlModuleDefinition(expected.ReviewedDefinition), normalizedDefinition)"), call));
        var rejection = call.Ancestors().OfType<IfStatementSyntax>().First();
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression(
            "!MatchesReviewedTriggerDefinition(normalizedDefinition, " +
            "NormalizeSqlModuleDefinition(expected.ReviewedDefinition))"), rejection.Condition));
        var statement = Assert.Single(Assert.IsType<BlockSyntax>(rejection.Statement).Statements);
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement(
            "errors.Add(CreateTriggerDefinitionMismatchMessage(expected.Name, " +
            "NormalizeSqlModuleDefinition(expected.ReviewedDefinition), normalizedDefinition));"), statement));
    }

    [Theory]
    [InlineData("CREATE TRIGGER", "create")]
    [InlineData("ALTER TRIGGER", "alter")]
    [InlineData("CREATE OR ALTER TRIGGER", "create-or-alter")]
    [InlineData("/* before */ create /* nested /* comment */ comment */ or alter -- header\ntrigger", "create-or-alter")]
    [InlineData("CREATE PROCEDURE", "other")]
    [InlineData("ALTER PROCEDURE", "other")]
    [InlineData("CREATE OR ALTER PROCEDURE", "other")]
    [InlineData("CREATE OR ALTERTRIGGER", "other")]
    [InlineData("CREATE [TRIGGER]", "other")]
    [InlineData("'CREATE OR ALTER TRIGGER'", "other")]
    [InlineData("EXECUTE AS OWNER; CREATE TRIGGER", "other")]
    public void Diagnostic_UsesOnlyAllowlistedDeclarationLabels(string declaration, string expectedLabel)
    {
        var reviewed = Normalize(Reviewed("LlmDispatchDeadlineTriggerDefinition"));
        var actual = Normalize($"{declaration} agent.PrivateObject ON agent.PrivateTable AFTER UPDATE AS RETURN;");
        var message = Message(reviewed, actual);
        Assert.Contains($"actual_declaration={expectedLabel};", message, StringComparison.Ordinal);
        Assert.Contains("reviewed_declaration=create-or-alter;", message, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateObject", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PrivateTable", message, StringComparison.OrdinalIgnoreCase);
        AssertMetadata(message, reviewed, actual);
    }

    [Theory]
    [InlineData("", "", 0, 0, 0)]
    [InlineData("", "SELECT", 0, 1, 1)]
    [InlineData("SELECT", "", 1, 0, 1)]
    [InlineData("SELECT 1", "SELECT 2", 2, 2, 2)]
    [InlineData("SELECT 1", "SELECT 1;", 2, 3, 3)]
    [InlineData("SELECT 1;", "SELECT 1", 3, 2, 3)]
    [InlineData("SELECT N'privateA';", "SELECT N'privateB';", 3, 3, 2)]
    [InlineData("SELECT 1;", " /* invisible */ select 1 ; -- invisible", 3, 3, 0)]
    public void Diagnostic_ReportsExactTokenCountsAndOneBasedDifference(
        string reviewedText, string actualText, int reviewedCount, int actualCount, int firstDifference)
    {
        var reviewed = Normalize(reviewedText);
        var actual = Normalize(actualText);
        var message = Message(reviewed, actual);
        Assert.Contains($"reviewed_tokens={reviewedCount}; actual_tokens={actualCount}; " +
            $"first_difference_token={firstDifference}]", message, StringComparison.Ordinal);
        AssertMetadata(message, reviewed, actual);
    }

    [Theory]
    [InlineData("LlmDispatchDeadlineTriggerDefinition")]
    [InlineData("LlmDispatchReleasedAccountingTriggerDefinition")]
    [InlineData("LlmOperationReleasedAccountingTriggerDefinition")]
    [InlineData("LlmTokenReservationRecoveryImmutableTriggerDefinition")]
    public void Diagnostic_DoesNotCanonicalizeAwayDeclarationOrBodyDrift(string field)
    {
        var text = Reviewed(field);
        var reviewed = Normalize(text);
        foreach (var changed in new[]
        {
            text.Replace("CREATE OR ALTER TRIGGER", "ALTER TRIGGER", StringComparison.Ordinal),
            text.Replace("SET NOCOUNT ON;", "SET NOCOUNT ON; RETURN;", StringComparison.Ordinal)
        })
        {
            var actual = Normalize(changed);
            Assert.NotEqual(reviewed, actual);
            var message = Message(reviewed, actual);
            AssertMetadata(message, reviewed, actual);
            Assert.DoesNotContain("first_difference_token=0]", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Diagnostic_IsBoundedSingleLineAndDoesNotRevealUntrustedModuleText()
    {
        const string secret = "PrivateCredential-DO-NOT-LOG";
        var text = "SELECT N'" + secret + new string('x', 1_000_000) +
            "\r\nforged-log-entry'; /* private comment */";
        var reviewed = Normalize(Reviewed("LlmDispatchDeadlineTriggerDefinition"));
        var actual = Normalize(text);
        var message = Message(reviewed, actual);
        AssertMetadata(message, reviewed, actual);
        Assert.InRange(message.Length, 1, 700);
        Assert.DoesNotContain(secret, message, StringComparison.Ordinal);
        Assert.DoesNotContain("forged-log-entry", message, StringComparison.Ordinal);
        Assert.DoesNotContain("private comment", message, StringComparison.Ordinal);
        Assert.All(message, character => Assert.InRange((int)character, 32, 126));
    }

    [SqlServerConfiguredTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostic_ReflectsActualStoredTriggerMetadataWithoutChangingRejection(bool changeBody)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var reviewedText = Reviewed("LlmDispatchDeadlineTriggerDefinition");
        if (changeBody)
        {
            await using var alter = connection.CreateCommand();
            alter.CommandText = reviewedText.Replace("SET NOCOUNT ON;", "SET NOCOUNT ON; RETURN;", StringComparison.Ordinal);
            await alter.ExecuteNonQueryAsync();
        }

        await using var metadata = connection.CreateCommand();
        metadata.CommandText = "SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(@name);";
        metadata.Parameters.AddWithValue("@name", "agent." + TriggerName);
        var actual = Normalize(Assert.IsType<string>(await metadata.ExecuteScalarAsync()));
        var reviewed = Normalize(reviewedText);
        var errors = new List<string>();
        await Assert.IsAssignableFrom<Task>(Method("ValidateTriggersAsync")
            .Invoke(null, [connection, errors, CancellationToken.None]));
        var prefix = $"TRIGGER:agent.{TriggerName} definition does not match the reviewed canonical definition";
        var mismatches = errors.Where(e => e.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (changeBody) Assert.NotEqual(reviewed, actual);
        // Independent concrete SQL spellings, not the production admission predicate.
        var reviewedSpellings = new[]
        {
            reviewed,
            Normalize(reviewedText.Replace("CREATE OR ALTER TRIGGER", "CREATE TRIGGER", StringComparison.Ordinal)),
            Normalize(reviewedText.Replace("CREATE OR ALTER TRIGGER", "ALTER TRIGGER", StringComparison.Ordinal))
        };
        if (reviewedSpellings.Contains(actual, StringComparer.Ordinal))
        {
            Assert.Empty(mismatches);
        }
        else
        {
            var message = Assert.Single(mismatches);
            Assert.Equal(Message(reviewed, actual), message);
            AssertMetadata(message, reviewed, actual);
        }
    }

    private static void AssertMetadata(string message, string reviewed, string actual)
    {
        Assert.StartsWith($"TRIGGER:agent.{TriggerName} definition does not match the reviewed canonical definition; " +
            "diagnostic[v1 ", message, StringComparison.Ordinal);
        Assert.Contains($"reviewed_sha256={Hash(reviewed)}; actual_sha256={Hash(actual)};", message, StringComparison.Ordinal);
        var left = reviewed.Length == 0 ? [] : reviewed.Split(Separator);
        var right = actual.Length == 0 ? [] : actual.Split(Separator);
        var index = Enumerable.Range(0, Math.Max(left.Length, right.Length))
            .Where(i => i >= left.Length || i >= right.Length || left[i] != right[i])
            .Select(i => i + 1).FirstOrDefault();
        Assert.Contains($"reviewed_tokens={left.Length}; actual_tokens={right.Length}; " +
            $"first_difference_token={index}]", message, StringComparison.Ordinal);
        Assert.InRange(message.Length, 1, 700);
    }

    private static string Reviewed(string field) =>
        Assert.IsType<string>(Validator.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));

    private static MethodInfo Method(string name) =>
        Assert.IsAssignableFrom<MethodInfo>(Validator.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));

    private static string Normalize(string text) =>
        Assert.IsType<string>(Method("NormalizeSqlModuleDefinition").Invoke(null, [text]));

    private static string Message(string reviewed, string actual) =>
        Assert.IsType<string>(Method("CreateTriggerDefinitionMismatchMessage").Invoke(null, [TriggerName, reviewed, actual]));

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
