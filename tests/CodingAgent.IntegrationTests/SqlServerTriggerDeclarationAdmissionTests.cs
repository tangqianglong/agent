using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Journal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerTriggerDeclarationAdmissionTests(SqlServerAgentJobStoreDatabase database)
{
    private const char Separator = '\u001f';
    private const string Header = "CREATE OR ALTER TRIGGER";
    private const string TriggerName = "TR_AgentRunAttempts_EnforceLlmDispatchDeadline";
    private static readonly Type Validator = typeof(SqlServerActionJournalRepository).Assembly.GetType(
        "CodingAgent.Api.Journal.SqlServerActionJournalSchemaValidator", throwOnError: true)!;

    [Theory]
    [InlineData("LlmDispatchDeadlineTriggerDefinition", "5219969da431f835aaa08508f1783979dc69f5bf1ce5ae9b1ea4892207db76a6")]
    [InlineData("LlmDispatchReleasedAccountingTriggerDefinition", "b876ab14efb7b955481dd87128a612b5b95d40ab7f175e0e3383e1958afbf7d9")]
    [InlineData("LlmOperationReleasedAccountingTriggerDefinition", "a728da430031f8bbdd9124076ce13a19e3c2de3471819ff9d5d90ac47231ebe8")]
    [InlineData("LlmTokenReservationRecoveryImmutableTriggerDefinition", "e8fb197ab2e06d7c8f558c6db6f64480ccc56ce2cb80727db1da8dfc03807a74")]
    public void Hosted483_EntireStoredDefinitionHashMatchesOnlyCreateDeclarationChange(string field, string storedHash)
    {
        // Pinned run34144747050/attempt1, commit2278ca8; no stored SQL or private payload is logged.
        var reviewed = Normalize(Reviewed(field));
        var candidate = Normalize(WithDeclaration(Reviewed(field), "CREATE"));
        Assert.Equal(storedHash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(candidate))));
        var left = reviewed.Split(Separator);
        var right = candidate.Split(Separator);
        Assert.Equal(left.Length - 2, right.Length);
        Assert.Equal(left[3..], right[1..]);
    }

    [Theory]
    [InlineData("LlmDispatchDeadlineTriggerDefinition", "CREATE")]
    [InlineData("LlmDispatchDeadlineTriggerDefinition", "ALTER")]
    [InlineData("LlmDispatchDeadlineTriggerDefinition", "CREATE OR ALTER")]
    [InlineData("LlmDispatchReleasedAccountingTriggerDefinition", "CREATE")]
    [InlineData("LlmDispatchReleasedAccountingTriggerDefinition", "ALTER")]
    [InlineData("LlmDispatchReleasedAccountingTriggerDefinition", "CREATE OR ALTER")]
    [InlineData("LlmOperationReleasedAccountingTriggerDefinition", "CREATE")]
    [InlineData("LlmOperationReleasedAccountingTriggerDefinition", "ALTER")]
    [InlineData("LlmOperationReleasedAccountingTriggerDefinition", "CREATE OR ALTER")]
    [InlineData("LlmTokenReservationRecoveryImmutableTriggerDefinition", "CREATE")]
    [InlineData("LlmTokenReservationRecoveryImmutableTriggerDefinition", "ALTER")]
    [InlineData("LlmTokenReservationRecoveryImmutableTriggerDefinition", "CREATE OR ALTER")]
    public void Admission_AcceptsOnlyDeclarationChangeWithExactReviewedSuffix(string field, string declaration)
    {
        var reviewed = Normalize(Reviewed(field));
        var actual = Normalize(WithDeclaration(Reviewed(field), declaration));
        Assert.True(Matches(actual, reviewed), "An exact reviewed trigger must not be rejected solely for its DDL declaration spelling.");
    }

    [Theory]
    [InlineData("LlmDispatchDeadlineTriggerDefinition")]
    [InlineData("LlmDispatchReleasedAccountingTriggerDefinition")]
    [InlineData("LlmOperationReleasedAccountingTriggerDefinition")]
    [InlineData("LlmTokenReservationRecoveryImmutableTriggerDefinition")]
    public void Admission_RejectsEverySuffixTokenReplacementDeletionAndInsertion(string field)
    {
        var reviewed = Normalize(Reviewed(field));
        foreach (var declaration in new[] { "CREATE", "ALTER", "CREATE OR ALTER" })
        {
            var tokens = Normalize(WithDeclaration(Reviewed(field), declaration)).Split(Separator);
            var start = declaration == "CREATE OR ALTER" ? 4 : 2;
            for (var index = start; index < tokens.Length; index++)
            {
                var replaced = tokens.ToArray();
                replaced[index] = "__unreviewed_token__";
                Assert.False(Matches(string.Join(Separator, replaced), reviewed));
                Assert.False(Matches(string.Join(Separator, tokens.Where((_, i) => i != index)), reviewed));
                Assert.False(Matches(string.Join(Separator,
                    tokens.Take(index).Concat(["__unreviewed_token__"]).Concat(tokens.Skip(index))), reviewed));
            }
            Assert.False(Matches(string.Join(Separator, tokens) + Separator + "return", reviewed));
        }
    }

    [Theory]
    [InlineData("LlmDispatchDeadlineTriggerDefinition")]
    [InlineData("LlmDispatchReleasedAccountingTriggerDefinition")]
    [InlineData("LlmOperationReleasedAccountingTriggerDefinition")]
    [InlineData("LlmTokenReservationRecoveryImmutableTriggerDefinition")]
    public void Admission_RejectsMalformedOrEmbeddedDeclarationsAndUnreviewedHeaders(string field)
    {
        var reviewed = Normalize(Reviewed(field));
        foreach (var header in new[]
        {
            "CREATE OR TRIGGER", "CREATE OR ALTERTRIGGER", "CREATE [TRIGGER]", "ALTER [TRIGGER]",
            "CREATE PROCEDURE", "ALTER PROCEDURE", "CREATE OR ALTER PROCEDURE", "TRIGGER",
            "CREATE CREATE TRIGGER", "CREATE OR OR ALTER TRIGGER", "EXECUTE AS OWNER; CREATE TRIGGER",
            "SELECT N'CREATE OR ALTER TRIGGER'; CREATE TRIGGER", "CREATE; TRIGGER", "ALTER; TRIGGER",
            "CREATE OR ALTER OR TRIGGER", "DROP TRIGGER", "'CREATE TRIGGER'", ""
        })
        {
            var malformed = Normalize(Reviewed(field).Replace(Header, header, StringComparison.Ordinal));
            Assert.False(Matches(malformed, reviewed));
        }
        Assert.False(Matches("", reviewed));
        Assert.False(Matches(Normalize("CREATE TRIGGER"), reviewed));
        // Variant admission is anchored to the reviewed CREATE OR ALTER header, never an arbitrary suffix.
        Assert.False(Matches(Normalize(WithDeclaration(Reviewed(field), "ALTER")),
            Normalize(WithDeclaration(Reviewed(field), "CREATE"))));
    }

    [SqlServerConfiguredTheory]
    [InlineData("CREATE", false)]
    [InlineData("ALTER", false)]
    [InlineData("CREATE OR ALTER", false)]
    [InlineData("CREATE", true)]
    [InlineData("ALTER", true)]
    [InlineData("CREATE OR ALTER", true)]
    public async Task Admission_UsesActualStoredDefinitionAndStillRejectsBodyDrift(string declaration, bool changeBody)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        if (declaration == "CREATE")
        {
            await using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline;";
            await drop.ExecuteNonQueryAsync();
        }
        var reviewedText = Reviewed("LlmDispatchDeadlineTriggerDefinition");
        var actualText = WithDeclaration(reviewedText, declaration);
        if (changeBody)
            actualText = actualText.Replace("SET NOCOUNT ON;", "SET NOCOUNT ON; RETURN;", StringComparison.Ordinal);
        await using (var apply = connection.CreateCommand())
        {
            apply.CommandText = actualText;
            await apply.ExecuteNonQueryAsync();
        }
        await using var metadata = connection.CreateCommand();
        metadata.CommandText = "SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(@name);";
        metadata.Parameters.AddWithValue("@name", "agent." + TriggerName);
        var actual = Normalize(Assert.IsType<string>(await metadata.ExecuteScalarAsync()));
        var reviewed = Normalize(reviewedText);
        var errors = new List<string>();
        await Assert.IsAssignableFrom<Task>(Method("ValidateTriggersAsync")
            .Invoke(null, [connection, errors, CancellationToken.None]));
        if (changeBody)
        {
            Assert.False(Matches(actual, reviewed));
            var expected = Assert.IsType<string>(Method("CreateTriggerDefinitionMismatchMessage")
                .Invoke(null, [TriggerName, reviewed, actual]));
            Assert.Equal(expected, Assert.Single(errors));
        }
        else
        {
            Assert.True(Matches(actual, reviewed));
            Assert.Empty(errors);
        }
    }

    private static string WithDeclaration(string reviewed, string declaration)
    {
        Assert.StartsWith(Header, reviewed, StringComparison.Ordinal);
        return declaration + " TRIGGER" + reviewed[Header.Length..];
    }

    private static string Reviewed(string field) =>
        Assert.IsType<string>(Validator.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));

    private static MethodInfo Method(string name) =>
        Assert.IsAssignableFrom<MethodInfo>(Validator.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));

    private static string Normalize(string text) =>
        Assert.IsType<string>(Method("NormalizeSqlModuleDefinition").Invoke(null, [text]));

    private static bool Matches(string actual, string reviewed) =>
        Assert.IsType<bool>(Method("MatchesReviewedTriggerDefinition").Invoke(null, [actual, reviewed]));
}
