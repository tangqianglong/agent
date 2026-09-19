using System.Data;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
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
public sealed class SqlServerCheckDefinitionDiagnosticTests(SqlServerAgentJobStoreDatabase database)
{
    public static IEnumerable<object[]> Cases =>
    [
        ["SqlServerAgentJobStore", "ValidateDatabaseObjectDefinitionsAsync", "CK_AgentJobs_IdempotencyPair", "36c038dbf65de6d13926235d68cf6931fe0bb1239c7d40c604c6292db04013b0"],
        ["SqlServerAgentJobStore", "ValidateDecisionIdempotencyConstraintAsync", "CK_AgentJobs_DecisionIdempotencyPair", "d92a2e41f78478b611af24df1c41067347bf8b03b9cfba12c3dd4e0fe6bd7b18"],
        ["SqlServerAgentJobStore", "ValidateResourceOwnerConstraintAsync", "CK_AgentJobs_ResourceOwner", "915a5828fbe3ba04fdb7d3d4a36f5d4ad5b0bf8205e2aa22f6cb563e7c613752"],
        ["SqlServerAgentJobStore", "ValidateRetryLineageConstraintAsync", "CK_AgentJobs_RetryLineage", "3e78f4e9a12baa113145588b0604a05c196e02d80164901565d5b4f08fb30835"],
        ["SqlServerAgentJobStore", "ValidateDeploymentRouteConstraintAsync", "CK_AgentJobs_DeploymentRouteIdentity", "533cd512673972fa3fa5b4a056f78b3df936219874e66c08b6f9ebca33f1674e"],
        ["SqlServerAgentJobStore", "ValidateNextAttemptConstraintAsync", "CK_AgentJobs_NextAttemptAt", "3553426b7a9d7855fab744f81447872918e9054b1b5eb0b54b79d815ab00c2cb"],
        ["SqlServerConversationMemory", "ValidateResourceOwnerConstraintAsync", "CK_AgentConversationEntries_ResourceOwner", "915a5828fbe3ba04fdb7d3d4a36f5d4ad5b0bf8205e2aa22f6cb563e7c613752"],
        ["SqlServerConversationMemory", "ValidateIdempotencyPairConstraintAsync", "CK_AgentConversationEntries_IdempotencyPair", "c7447069c4e824936964b61387bec6ee51f5b39f3de592c758c12a5eecefee3f"],
        ["SqlServerConversationMemory", "ValidateIdempotencyHashConstraintAsync", "CK_AgentConversationEntries_IdempotencyHashFormats", "d0ca3be298d0c827019d2b84e8f7b3cb7c5c2d19dd7baaca603b5e11a236680f"]
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public void RejectionGuardAndCanonicalStayExactWithDiagnosticOnlyInFailureBranch(
        string type, string methodName, string constraint, string canonicalHash)
    {
        Assert.Equal(canonicalHash, Hash(Reviewed(type, methodName)));
        var method = ReadMethod(type, IsGeneric(methodName) ? "ValidateCheckConstraintAsync" : methodName);
        var expected = IsGeneric(methodName) || methodName == "ValidateDecisionIdempotencyConstraintAsync"
            ? "expectedDefinition" : "expectedConstraint";
        var actual = methodName == "ValidateDatabaseObjectDefinitionsAsync" ? "constraintDefinition" : "definition";
        var guard = Assert.Single(method.DescendantNodes().OfType<IfStatementSyntax>(), statement =>
            SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression($"SqlServerDefinitionNormalizer.Normalize({actual}) != {expected}"), statement.Condition));
        var prefix = methodName == "ValidateDatabaseObjectDefinitionsAsync"
            ? $"\"CHECK_CONSTRAINT:AgentJobs:{constraint} has an incompatible definition\""
            : "$\"{objectName} has an incompatible definition\"";
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement(
            $"errors.Add({prefix} + SqlServerCheckDefinitionDiagnostic.Describe({expected}, SqlServerDefinitionNormalizer.Normalize({actual})));"), guard.Statement));
        Assert.Single(method.DescendantNodes().OfType<InvocationExpressionSyntax>(), call =>
            call.Expression.ToString() == "SqlServerCheckDefinitionDiagnostic.Describe");
        Assert.DoesNotContain("return", guard.Statement.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "", 0)]
    [InlineData("", "A", 1)]
    [InlineData("A", "", 1)]
    [InlineData("ABC", "ABC", 0)]
    [InlineData("ABC", "ABCD", 4)]
    [InlineData("SELECT(N'a')", "SELECT(N'A')", 10)]
    public void MetadataUsesIndependentHashesAndOneBasedOrdinalUtf16Position(string reviewed, string actual, int position)
    {
        var message = Describe(reviewed, actual);
        Assert.Equal(Expected(reviewed, actual, position), message);
        AssertBounded(message);
    }

    [Fact]
    public void UnicodeAndMalformedSurrogatesRetainUtf16PositionAndUtf8FallbackHash()
    {
        foreach (var (reviewed, actual, position) in new[]
        {
            ("\ud83d\ude00A", "\ud83d\ude00B", 3),
            ("\ud800", "\udc00", 1),
            ("\u00e9", "e\u0301", 1),
            (new string('a', 1023) + "\ud83d\ude00X", new string('a', 1023) + "\ud83d\ude00Y", 1026),
            ("A\ud800", "A", 2)
        })
        {
            var message = Describe(reviewed, actual);
            Assert.Equal(Expected(reviewed, actual, position), message);
            AssertBounded(message);
        }
        // UTF8 replacement hashes can coincide; diagnostics must never be an equality authority.
        Assert.Equal(Hash("\ud800"), Hash("\udc00"));
        Assert.NotEqual("\ud800", "\udc00");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4097)]
    [InlineData(1000000)]
    public void HostilePrivateSqlNeverAppearsInBoundedAsciiDiagnostic(int padding)
    {
        const string privateText = "customer-private-sql-literal";
        var actual = "CHECK(N'" + privateText + new string('x', padding) + "');\r\nforged-log-entry; /* private comment */\0";
        var reviewed = "(A=(1))";
        var message = Describe(reviewed, actual);
        Assert.Equal(Expected(reviewed, actual, 1), message);
        foreach (var value in new[] { privateText, "forged-log-entry", "private comment", "CHECK", "xxxx" })
            Assert.DoesNotContain(value, message, StringComparison.Ordinal);
        AssertBounded(message);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    public void DiagnosticIsInvariantUnderCurrentCulture(string name)
    {
        var original = CultureInfo.CurrentCulture;
        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
            Assert.Equal(Expected("i", "I", 1), Describe("i", "I"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public void LongInputsDoNotAllocateAnInputSizedUtf8Buffer()
    {
        var reviewed = new string('a', 1000000) + "\ud83d\ude00";
        var actual = reviewed + "x";
        var method = DiagnosticMethod();
        object[] arguments = [reviewed, actual];
        for (var i = 0; i < 8; i++) method.Invoke(null, arguments);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = Assert.IsType<string>(method.Invoke(null, arguments));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 32768, $"Diagnostic allocated {allocated} bytes for preallocated million-character inputs; ceiling=32768.");
        Assert.Equal(Expected(reviewed, actual, reviewed.Length + 1), result);
        AssertBounded(result);
    }

    [Fact]
    public void NullInputsFailExplicitlyRatherThanEmitMisleadingMetadata()
    {
        var method = DiagnosticMethod();
        foreach (var arguments in new object?[][] { [null, ""], ["", null] })
        {
            var exception = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, arguments));
            Assert.IsType<ArgumentNullException>(exception.InnerException);
        }
    }

    [Fact]
    public void HashingReusesReviewedBoundedUtilityWithoutDuplicatingUtf8Buffers()
    {
        Assert.NotNull(DiagnosticMethod());
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Jobs", "SqlServerCheckDefinitionDiagnostic.cs"));
        var calls = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        Assert.Equal(2, calls.Count(call => call.Expression.ToString() == "Utf8ContentHash.ComputeSha256"));
        Assert.DoesNotContain("Encoding.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ToCharArray", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Substring", source, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task ActualCatalog_NineMutationsRetainRefusalAndRestoreOriginalErrorsAndMetadata()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var row in Cases)
        {
            var type = (string)row[0];
            var method = (string)row[1];
            var constraint = (string)row[2];
            var reviewed = Reviewed(type, method);
            var original = await CatalogAsync(connection, constraint);
            Assert.False(original.Disabled);
            Assert.False(original.Untrusted);
            Assert.False(original.ReplicationExempt);
            var baseline = await ErrorsAsync(connection, type, method);
            var prefix = $"CHECK_CONSTRAINT:{original.Table}:{constraint} has an incompatible definition";
            AssertCatalogMismatch(baseline, prefix, reviewed, Normalize(original.Definition));
            try
            {
                await ReplaceCheckAsync(connection, original.Table, constraint, "(1 = 1)");
                var mutated = await CatalogAsync(connection, constraint);
                var actual = Normalize(mutated.Definition);
                Assert.NotEqual(reviewed, actual);
                var errors = await ErrorsAsync(connection, type, method);
                AssertCatalogMismatch(errors, prefix, reviewed, actual);
                Assert.Equal(baseline.Where(e => !e.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal),
                    errors.Where(e => !e.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal));
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => InitializeAsync(connectionString, type));
                    Assert.Contains(prefix + IndependentExpected(reviewed, actual), error.Message, StringComparison.Ordinal);
                }
            }
            finally
            {
                await ReplaceCheckAsync(connection, original.Table, constraint, original.Definition);
            }
            Assert.Equal(original, await CatalogAsync(connection, constraint));
            Assert.Equal(baseline.Order(StringComparer.Ordinal), (await ErrorsAsync(connection, type, method)).Order(StringComparer.Ordinal));
        }
    }

    private static void AssertCatalogMismatch(IReadOnlyList<string> errors, string prefix, string reviewed, string actual)
    {
        var mismatches = errors.Where(e => e.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (string.Equals(reviewed, actual, StringComparison.Ordinal)) Assert.Empty(mismatches);
        else Assert.Equal(prefix + IndependentExpected(reviewed, actual), Assert.Single(mismatches));
    }

    private static string IndependentExpected(string reviewed, string actual)
    {
        var position = Enumerable.Range(0, Math.Max(reviewed.Length, actual.Length))
            .Where(i => i >= reviewed.Length || i >= actual.Length || reviewed[i] != actual[i])
            .Select(i => i + 1).FirstOrDefault();
        return Expected(reviewed, actual, position);
    }

    private static string Expected(string reviewed, string actual, int position) => FormattableString.Invariant(
        $"; diagnostic[v1 reviewed_sha256={Hash(reviewed)}; actual_sha256={Hash(actual)}; reviewed_utf16={reviewed.Length}; actual_utf16={actual.Length}; first_difference_utf16={position}]");

    private static void AssertBounded(string message)
    {
        Assert.InRange(message.Length, 1, 320);
        Assert.All(message, character => Assert.InRange((int)character, 32, 126));
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool IsGeneric(string method) => method is "ValidateIdempotencyPairConstraintAsync" or "ValidateIdempotencyHashConstraintAsync";
    private static Type Validator(string type) => type == nameof(SqlServerAgentJobStore) ? typeof(SqlServerAgentJobStore) : typeof(SqlServerConversationMemory);
    private static MethodInfo DiagnosticMethod()
    {
        var type = typeof(SqlServerAgentJobStore).Assembly.GetType("CodingAgent.Api.Jobs.SqlServerCheckDefinitionDiagnostic");
        Assert.NotNull(type);
        return Assert.IsAssignableFrom<MethodInfo>(type.GetMethod("Describe", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));
    }
    private static string Describe(string reviewed, string actual) => Assert.IsType<string>(DiagnosticMethod().Invoke(null, [reviewed, actual]));
    private static string Normalize(string text) => Assert.IsType<string>(typeof(SqlServerAgentJobStore).Assembly
        .GetType("CodingAgent.Api.Jobs.SqlServerDefinitionNormalizer")!.GetMethod("Normalize", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [text]));

    private static MethodDeclarationSyntax ReadMethod(string type, string name)
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api",
            type == nameof(SqlServerAgentJobStore) ? "Jobs" : "Conversations", type + ".cs"));
        return Assert.Single(CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.ValueText == name);
    }

    private static string Reviewed(string type, string method)
    {
        var node = ReadMethod(type, method);
        if (IsGeneric(method))
            return StringConstant(Assert.IsType<InvocationExpressionSyntax>(node.ExpressionBody!.Expression).ArgumentList.Arguments[2].Expression);
        return StringConstant(Assert.Single(node.DescendantNodes().OfType<VariableDeclaratorSyntax>(),
            variable => variable.Identifier.ValueText is "expectedConstraint" or "expectedDefinition").Initializer!.Value);
    }

    private static string StringConstant(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal => Assert.IsType<string>(literal.Token.Value),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) => StringConstant(binary.Left) + StringConstant(binary.Right),
        _ => throw new InvalidOperationException("Unexpected canonical constant expression.")
    };

    private static async Task<IReadOnlyList<string>> ErrorsAsync(SqlConnection connection, string type, string methodName)
    {
        var method = Validator(type).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)!;
        if (method.GetParameters().Length == 2)
            return await Assert.IsAssignableFrom<Task<IReadOnlyList<string>>>(method.Invoke(null, [connection, CancellationToken.None]));
        var errors = new List<string>();
        await Assert.IsAssignableFrom<Task>(method.Invoke(null, [connection, errors, CancellationToken.None]));
        return errors;
    }

    private static async Task<CheckCatalog> CatalogAsync(SqlConnection connection, string constraint)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = "SELECT t.name, cc.is_disabled, cc.is_not_trusted, cc.is_not_for_replication, cc.definition " +
            "FROM sys.check_constraints cc JOIN sys.tables t ON t.object_id = cc.parent_object_id " +
            "JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = N'agent' AND cc.name = @Name;";
        command.Parameters.Add(new SqlParameter("@Name", SqlDbType.NVarChar, 128) { Value = constraint });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = new CheckCatalog(reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetString(4));
        Assert.False(await reader.ReadAsync());
        return result;
    }

    private static async Task ReplaceCheckAsync(SqlConnection connection, string table, string constraint, string definition)
    {
        Assert.Contains(table, new[] { "AgentJobs", "AgentConversationEntries" });
        Assert.Contains(Cases, row => (string)row[2] == constraint &&
            ((string)row[0] == nameof(SqlServerAgentJobStore) ? "AgentJobs" : "AgentConversationEntries") == table);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        // Fixed test-owned identifiers and catalog text from this isolated database only.
        command.CommandText = $"ALTER TABLE agent.[{table}] DROP CONSTRAINT [{constraint}]; " +
            $"ALTER TABLE agent.[{table}] WITH CHECK ADD CONSTRAINT [{constraint}] CHECK {definition}; " +
            $"ALTER TABLE agent.[{table}] WITH CHECK CHECK CONSTRAINT [{constraint}];";
        await command.ExecuteNonQueryAsync();
    }

    private static Task InitializeAsync(string connectionString, string type)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CodingAgent"] = connectionString,
            ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
        }).Build();
        if (type == nameof(SqlServerConversationMemory))
        {
            var options = new AgentConversationOptions();
            return new SqlServerConversationMemory(configuration, options,
                new ConversationPayloadAdmissionGate(options.MaxInFlightPayloadMemoryBytes), NullLogger<SqlServerConversationMemory>.Instance)
                .InitializeAsync(CancellationToken.None);
        }
        var legacy = new FileAgentJobStore(Path.Combine(Path.GetTempPath(), "CodingAgent", "check-diagnostic", Guid.NewGuid().ToString("N")),
            NullLogger<FileAgentJobStore>.Instance);
        return new SqlServerAgentJobStore(configuration, legacy, NullLogger<SqlServerAgentJobStore>.Instance,
            new AgentDeploymentRouteIdentity(AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion, new string('a', 64)), new AgentJobOptions())
            .InitializeAsync(CancellationToken.None);
    }

    private sealed record CheckCatalog(string Table, bool Disabled, bool Untrusted, bool ReplicationExempt, string Definition);
}
