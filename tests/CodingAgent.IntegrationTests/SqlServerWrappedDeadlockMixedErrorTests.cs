using System.Reflection;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class SqlServerWrappedDeadlockMixedErrorTests
{
    public static IEnumerable<object[]> Bundles(string kind)
    {
        int[][] bundles = kind switch
        {
            "mixed" => [[1205, -2], [1205, 64], [1205, 2627], [1205, 3621, -2], [1205, 3621, 1205, 50000, 3621]],
            "confirmed" => [[1205], [1205, 3621], [1205, 1205], [1205, 3621, 1205, 3621]],
            "nonleading" => [[3621, 1205], [-2, 1205], [64, 1205], [3621], [3621, 3621]],
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        foreach (var bundle in bundles)
        {
            yield return [false, bundle];
            yield return [true, bundle];
        }
    }

    [Theory]
    [MemberData(nameof(Bundles), "mixed")]
    public async Task ActualWrapperPath_MixedBundleStopsWithoutReplacingTheWrapper(bool expiry, int[] numbers)
    {
        var sql = SqlFailure(numbers);
        var failure = Wrap(expiry, sql);
        var marker = new object();
        failure.Data["fixture-marker"] = marker;
        var attempts = 0;

        var actual = await Record.ExceptionAsync(() => Execute(expiry, token =>
        {
            Assert.True(token.CanBeCanceled);
            attempts++;
            return attempts == 1 ? Task.FromException<object>(failure) : Task.FromResult(new object());
        }));

        Assert.Same(failure, actual);
        Assert.Same(sql, failure.InnerException);
        Assert.Same(marker, failure.Data["fixture-marker"]);
        Assert.Single(failure.Data);
        Assert.Equal(1, attempts);
        Assert.Equal(numbers, sql.Errors.Cast<SqlError>().Select(error => error.Number));
    }

    [Theory]
    [MemberData(nameof(Bundles), "confirmed")]
    public async Task ActualWrapperPath_ConfirmedVictimsKeepTheSameDeadlineAndReceipt(bool expiry, int[] numbers)
    {
        var failure = Wrap(expiry, SqlFailure(numbers));
        var receipt = new object();
        var tokens = new List<CancellationToken>();

        var result = await Execute(expiry, token =>
        {
            tokens.Add(token);
            return tokens.Count == 1 ? Task.FromException<object>(failure) : Task.FromResult(receipt);
        });

        Assert.Same(receipt, result);
        Assert.Equal(2, tokens.Count);
        Assert.True(tokens[0].CanBeCanceled);
        Assert.Equal(tokens[0], tokens[1]);
    }

    [Theory]
    [MemberData(nameof(Bundles), "nonleading")]
    public async Task ActualWrapperPath_DoesNotAuthorizeNonleadingVictimOrTerminationAlone(bool expiry, int[] numbers)
    {
        var failure = Wrap(expiry, SqlFailure(numbers));
        var attempts = 0;
        var actual = await Record.ExceptionAsync(() => Execute(expiry, _ =>
        {
            attempts++;
            return attempts == 1 ? Task.FromException<object>(failure) : Task.FromResult(new object());
        }));

        Assert.Same(failure, actual);
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(false, "raw")]
    [InlineData(true, "raw")]
    [InlineData(false, "nested")]
    [InlineData(true, "nested")]
    [InlineData(false, "wrong-domain")]
    [InlineData(true, "wrong-domain")]
    [InlineData(false, "message")]
    [InlineData(true, "message")]
    [InlineData(false, "aggregate")]
    [InlineData(true, "aggregate")]
    public async Task ActualWrapperPath_PreservesItsExactImmediateDomainBoundary(bool expiry, string shape)
    {
        var sql = SqlFailure(1205);
        var failure = shape switch
        {
            "raw" => sql,
            "nested" => Wrap(expiry, new InvalidOperationException("nested", sql)),
            "wrong-domain" => Wrap(!expiry, sql),
            "message" => Wrap(expiry, null),
            "aggregate" => Wrap(expiry, new AggregateException(sql)),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var attempts = 0;
        var actual = await Record.ExceptionAsync(() => Execute(expiry, _ =>
        {
            attempts++;
            return attempts == 1 ? Task.FromException<object>(failure) : Task.FromResult(new object());
        }));

        Assert.Same(failure, actual);
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualWrapperPath_AmbiguityAfterConfirmedRetryStopsWithTheLatestWrapper(bool expiry)
    {
        var first = Wrap(expiry, SqlFailure(1205, 3621));
        var terminal = Wrap(expiry, SqlFailure(1205, 3621, 64));
        var attempts = 0;
        var actual = await Record.ExceptionAsync(() => Execute(expiry, _ =>
        {
            attempts++;
            return attempts < 3
                ? Task.FromException<object>(attempts == 1 ? first : terminal)
                : Task.FromResult(new object());
        }));

        Assert.Same(terminal, actual);
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualWrapperPath_CallerCancellationStillWinsBeforeAnotherAttempt(bool expiry)
    {
        using var caller = new CancellationTokenSource();
        var attempts = 0;
        var actual = await Record.ExceptionAsync(() => Execute(expiry, _ =>
        {
            attempts++;
            caller.Cancel();
            return Task.FromException<object>(Wrap(expiry, SqlFailure(1205, 3621)));
        }, caller.Token));

        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(actual).CancellationToken);
        Assert.Equal(1, attempts);
    }

    private static Exception Wrap(bool expiry, Exception? inner) => expiry
        ? new CommandApprovalExpiryUnavailableException("1205 deadlock-looking fixture", inner)
        : new RetainedGitReferenceStoreUnavailableException("1205 deadlock-looking fixture", inner);

    // Invoke the actual domain deadline/retry entry points, but supply an in-memory
    // database-only delegate. No connection or SQL server is opened by these fixtures.
    private static Task<object> Execute(bool expiry, Func<CancellationToken, Task<object>> operation,
        CancellationToken cancellationToken = default)
    {
        if (expiry)
        {
            var method = typeof(SqlServerCommandApprovalExpiryStore).GetMethod("ExecuteWithDeadlineAsync",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(method);
            return (Task<object>)method.MakeGenericMethod(typeof(object)).Invoke(null, [15, operation, cancellationToken])!;
        }

        var store = new SqlServerRetainedGitReferenceStore(
            "Server=127.0.0.1,1;Database=wrapped_fixture;Integrated Security=true;Encrypt=true;Pooling=false;ConnectRetryCount=0",
            new AgentCommitRetentionOptions { CommandTimeoutSeconds = 15 });
        var retentionMethod = typeof(SqlServerRetainedGitReferenceStore).GetMethod("ExecuteWithDeadlockRetryAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(retentionMethod);
        return (Task<object>)retentionMethod.MakeGenericMethod(typeof(object)).Invoke(store, [operation, cancellationToken])!;
    }

    private static SqlException SqlFailure(params int[] numbers)
    {
        var errorConstructor = typeof(SqlError).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(Exception)], null);
        Assert.NotNull(errorConstructor);
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        var add = typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(add);
        foreach (var number in numbers)
        {
            add.Invoke(errors, [errorConstructor.Invoke([number, (byte)1, (byte)13, "fixture", "opaque diagnostic", "fixture", 1, null])]);
        }
        var constructor = typeof(SqlException).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(string), typeof(SqlErrorCollection), typeof(Exception), typeof(Guid)], null);
        Assert.NotNull(constructor);
        var failure = Assert.IsType<SqlException>(constructor.Invoke(["opaque SQL diagnostic", errors, null, Guid.Empty]));
        Assert.Equal(numbers[0], failure.Number);
        Assert.Equal(numbers, failure.Errors.Cast<SqlError>().Select(error => error.Number));
        return failure;
    }
}
