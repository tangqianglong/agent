using System.Collections.Concurrent;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerFixtureCleanupTests
{
    private const string First = "CodingAgentStoreTest_00000000000000000000000000000001";
    private const string Second = "CodingAgentStoreTest_00000000000000000000000000000002";
    private const string Third = "CodingAgentStoreTest_00000000000000000000000000000003";
    private const string Later = "CodingAgentStoreTest_00000000000000000000000000000004";

    [Fact]
    public async Task Cleanup_RejectsNullRegistry()
    {
        var error = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(null!, _ => Task.CompletedTask));
        Assert.Equal("databases", error.ParamName);
    }

    [Fact]
    public async Task Cleanup_RejectsNullCallbackBeforeConsumingOwnership()
    {
        var owned = Owned(First, Second);
        var error = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, null!));
        Assert.Equal("dropDatabaseAsync", error.ParamName);
        AssertNames([First, Second], owned);
    }

    [Fact]
    public async Task Cleanup_EmptyRegistryDoesNotCallDrop()
    {
        await SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync([], _ =>
            throw new InvalidOperationException("An empty registry must not connect."));
    }

    [Fact]
    public async Task Cleanup_SuccessDropsEachOwnedNameOnceAndRepeatedDisposeIsEmpty()
    {
        var owned = Owned(First, Second, Third);
        var calls = new List<string>();
        Task Drop(string name)
        {
            calls.Add(name);
            return Task.CompletedTask;
        }

        await SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, Drop);
        AssertNames([First, Second, Third], calls);
        Assert.Empty(owned);
        await SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, Drop);
        AssertNames([First, Second, Third], calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Cleanup_FailureAtAnyPositionAttemptsRemainingNamesAndRetainsOnlyFailure(int failurePosition)
    {
        var owned = Owned(First, Second, Third);
        var calls = new List<string>();
        var cause = new InvalidOperationException("injected drop failure");
        string? failedName = null;
        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, name =>
            {
                calls.Add(name);
                if (calls.Count - 1 == failurePosition)
                {
                    failedName = name;
                    throw cause;
                }
                return Task.CompletedTask;
            }));

        AssertNames([First, Second, Third], calls);
        Assert.NotNull(failedName);
        AssertNames([failedName], owned);
        AssertFailure(Assert.Single(error.InnerExceptions), failedName, cause);
    }

    [Fact]
    public async Task Cleanup_CollectsAllAsyncFailuresWithoutFlatteningOrReplacingCauses()
    {
        var owned = Owned(First, Second, Third);
        var causes = new Dictionary<string, Exception>
        {
            [First] = new InvalidOperationException("first failure"),
            [Third] = new AggregateException("nested failure", new IOException("inner failure"))
        };
        var calls = new List<string>();
        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, async name =>
            {
                await Task.Yield();
                calls.Add(name);
                if (causes.TryGetValue(name, out var cause)) throw cause;
            }));

        AssertNames([First, Second, Third], calls);
        AssertNames(causes.Keys, owned);
        Assert.Equal(causes.Count, error.InnerExceptions.Count);
        foreach (var (name, cause) in causes)
        {
            var wrapped = Assert.Single(error.InnerExceptions, item => ReferenceEquals(cause, item.InnerException));
            AssertFailure(wrapped, name, cause);
            Assert.NotNull(cause.StackTrace);
        }
    }

    [Fact]
    public async Task Cleanup_NextPassRetriesOnlyFailedNamesAndThenBecomesEmpty()
    {
        var owned = Owned(First, Second, Third);
        await Assert.ThrowsAsync<AggregateException>(() =>
            SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, name => name == Second
                ? Task.FromException(new IOException("temporary failure")) : Task.CompletedTask));
        AssertNames([Second], owned);
        var calls = new List<string>();
        Task Drop(string name)
        {
            calls.Add(name);
            return Task.CompletedTask;
        }

        await SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, Drop);
        AssertNames([Second], calls);
        Assert.Empty(owned);
        await SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, Drop);
        AssertNames([Second], calls);
    }

    [Fact]
    public async Task Cleanup_PersistentFailuresAreAttemptedOnlyOncePerPassAndStayOwned()
    {
        var owned = Owned(First, Second, Third);
        for (var pass = 0; pass < 2; pass++)
        {
            var calls = new List<string>();
            var error = await Assert.ThrowsAsync<AggregateException>(() =>
                SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, async name =>
                {
                    await Task.Yield();
                    calls.Add(name);
                    throw new IOException("persistent failure");
                }).WaitAsync(TimeSpan.FromSeconds(10)));
            AssertNames([First, Second, Third], calls);
            AssertNames([First, Second, Third], owned);
            Assert.Equal(3, error.InnerExceptions.Count);
        }
    }

    [Fact]
    public async Task Cleanup_CanceledDropIsReportedWithoutAbandoningOtherOwnership()
    {
        var owned = Owned(First, Second, Third);
        var cause = new OperationCanceledException("injected cancellation");
        var calls = new List<string>();
        var cleanup = SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, name =>
        {
            calls.Add(name);
            return name == Second ? Task.FromException(cause) : Task.CompletedTask;
        });
        var error = await Assert.ThrowsAsync<AggregateException>(() => cleanup);
        Assert.True(cleanup.IsFaulted);
        AssertNames([First, Second, Third], calls);
        AssertNames([Second], owned);
        AssertFailure(Assert.Single(error.InnerExceptions), Second, cause);
    }

    [Fact]
    public async Task Cleanup_RegistrationsDuringPassRemainForNextPass()
    {
        var owned = Owned(First);
        var calls = new List<string>();
        await SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, name =>
        {
            calls.Add(name);
            if (name == First) owned.Add(Later);
            return Task.CompletedTask;
        });
        AssertNames([First], calls);
        AssertNames([Later], owned);
        await SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, name =>
        {
            calls.Add(name);
            return Task.CompletedTask;
        });
        AssertNames([First, Later], calls);
        Assert.Empty(owned);
    }

    [Fact]
    public async Task Cleanup_FailureAndLateRegistrationBothRemainPending()
    {
        var owned = Owned(First, Second);
        var calls = new List<string>();
        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, name =>
            {
                calls.Add(name);
                if (name == First)
                {
                    owned.Add(Later);
                    throw new IOException("retain original and newly registered ownership");
                }
                return Task.CompletedTask;
            }));
        Assert.Single(error.InnerExceptions);
        AssertNames([First, Second], calls);
        AssertNames([First, Later], owned);
    }

    [Fact]
    public async Task Cleanup_AwaitsEachDropBeforeReportingCompletion()
    {
        var owned = Owned(First, Second);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var cleanup = SqlServerAgentJobStoreDatabase.DisposeDatabasesAsync(owned, async name =>
        {
            calls.Add(name);
            await release.Task;
        });
        try
        {
            Assert.False(cleanup.IsCompleted);
            Assert.Single(calls);
        }
        finally
        {
            release.TrySetResult();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(10));
        }
        AssertNames([First, Second], calls);
        Assert.Empty(owned);
    }

    [Fact]
    public async Task Cleanup_UninitializedActualFixtureDoesNotConnect()
    {
        var fixture = new SqlServerAgentJobStoreDatabase();
        var reason = fixture.UnavailableReason;
        await fixture.DisposeAsync();
        Assert.False(fixture.IsAvailable);
        Assert.Null(fixture.ConnectionString);
        Assert.Equal(reason, fixture.UnavailableReason);
    }

    [Fact]
    public void Cleanup_ActualDisposeUsesOwnedRegistryAndUnchangedSqlDropOperation()
    {
        var expectedBody = """"
            {
                if (_masterConnectionString is null) return;
                await DisposeDatabasesAsync(_databases, async databaseName =>
                {
                    await using var connection = new SqlConnection(WithDatabase(_masterConnectionString, "master"));
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = $"""
                        IF DB_ID(@DatabaseName) IS NOT NULL
                        BEGIN
                            ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                            DROP DATABASE [{databaseName}];
                        END;
                        """;
                    command.Parameters.Add(new SqlParameter("@DatabaseName", SqlDbType.NVarChar, 128) { Value = databaseName });
                    await command.ExecuteNonQueryAsync();
                });
            }
            """";
        // Match source indentation because interpolated raw-string text is part of the syntax tree.
        var expected = SyntaxFactory.ParseStatement("    " + expectedBody.Replace("\n", "\n    ", StringComparison.Ordinal));
        Assert.True(SyntaxFactory.AreEquivalent(expected, ReadMethod("DisposeAsync").Body),
            "Actual teardown must use only its owned registry and preserve the existing master/drop SQL operation.");
    }

    [Fact]
    public void Cleanup_CreationRegistersOwnershipOnlyAfterSuccessfulCreateAndPreservesInitialization()
    {
        var expected = SyntaxFactory.ParseStatement("""
            {
                if (_masterConnectionString is null)
                    throw new InvalidOperationException("SQL integration tests are disabled.");

                var databaseName = "CodingAgentStoreTest_" + Guid.NewGuid().ToString("N");
                await using (var connection = new SqlConnection(WithDatabase(_masterConnectionString, "master")))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = $"CREATE DATABASE [{databaseName}];";
                    await command.ExecuteNonQueryAsync();
                }
                _databases.Add(databaseName);

                var databaseConnection = WithDatabase(_masterConnectionString, databaseName);
                await SqlServerFixtureFileGrowth.ConfigureAsync(databaseConnection);
                if (!string.IsNullOrWhiteSpace(schema))
                    await ExecuteBatchesAsync(databaseConnection, schema);
                return databaseConnection;
            }
            """);
        Assert.True(SyntaxFactory.AreEquivalent(expected, ReadMethod("CreateDatabaseAsync").Body),
            "Failed CREATE must never claim a potentially preexisting database; schema/growth initialization remains unchanged.");
    }

    private static ConcurrentBag<string> Owned(params string[] names) => new(names);

    private static void AssertNames(IEnumerable<string> expected, IEnumerable<string> actual) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));

    private static void AssertFailure(Exception wrapped, string name, Exception cause)
    {
        Assert.IsType<InvalidOperationException>(wrapped);
        Assert.Contains(name, wrapped.Message, StringComparison.Ordinal);
        Assert.Same(cause, wrapped.InnerException);
    }

    private static MethodDeclarationSyntax ReadMethod(string name)
    {
        var file = RepositoryTestPaths.GetRepositoryFile(
            "tests", "CodingAgent.IntegrationTests", "SqlServerAgentJobStoreTests.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
        var fixture = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(),
            type => type.Identifier.ValueText == nameof(SqlServerAgentJobStoreDatabase));
        return Assert.Single(fixture.Members.OfType<MethodDeclarationSyntax>(),
            method => method.Identifier.ValueText == name);
    }
}
