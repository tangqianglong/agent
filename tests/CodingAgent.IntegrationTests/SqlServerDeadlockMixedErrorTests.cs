using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Observability;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class SqlServerDeadlockMixedErrorTests
{
    public static IEnumerable<object[]> MixedErrors()
    {
        int[][] bundles =
        [
            [1205, -2],
            [1205, 0],
            [1205, 64],
            [1205, 233],
            [1205, 40197],
            [1205, 40613],
            [1205, 2627],
            [1205, 2601],
            [1205, 1222],
            [1205, 3960],
            [1205, 50000],
            [1205, 1204],
            [1205, 3621, -2],
            [1205, 3621, 64, 1205],
            [1205, 3621, 1205, 50000, 3621]
        ];
        foreach (var bundle in bundles)
        {
            yield return [false, bundle];
            yield return [true, bundle];
        }
    }

    public static IEnumerable<object[]> ConfirmedDeadlocks()
    {
        int[][] bundles = [[1205], [1205, 3621], [1205, 1205], [1205, 3621, 1205, 3621]];
        foreach (var bundle in bundles)
        {
            yield return [false, bundle];
            yield return [true, bundle];
        }
    }

    public static IEnumerable<object[]> NonLeadingDeadlocks()
    {
        int[][] bundles = [[3621, 1205], [-2, 1205], [64, 1205], [3621], [3621, 3621]];
        foreach (var bundle in bundles)
        {
            yield return [false, bundle];
            yield return [true, bundle];
        }
    }

    [Theory]
    [MemberData(nameof(MixedErrors))]
    public async Task DefaultDetector_MixedSqlErrorsNeverAuthorizeAnotherAttempt(bool generic, int[] numbers)
    {
        var failure = SqlFailure(numbers);
        var attempts = 0;
        var delays = 0;
        var marker = new object();
        failure.Data["fixture-marker"] = marker;
        using var caller = new CancellationTokenSource();
        var policy = Policy((_, token) =>
        {
            Assert.Equal(caller.Token, token);
            delays++;
            return Task.CompletedTask;
        });

        var actual = await Record.ExceptionAsync(() => Execute(policy, generic, token =>
        {
            Assert.Equal(caller.Token, token);
            attempts++;
            return attempts == 1 ? Task.FromException<object>(failure) : Task.FromResult(new object());
        }, caller.Token));

        Assert.Same(failure, actual);
        Assert.Equal(1, attempts);
        Assert.Equal(0, delays);
        Assert.Same(marker, failure.Data["fixture-marker"]);
        Assert.Single(failure.Data);
        Assert.Null(failure.InnerException);
        Assert.Equal(numbers, failure.Errors.Cast<SqlError>().Select(error => error.Number));
        Assert.Contains(nameof(SqlServerDeadlockRetryPolicy.ExecuteAsync), failure.StackTrace);
    }

    [Theory]
    [MemberData(nameof(ConfirmedDeadlocks))]
    public async Task DefaultDetector_ConfirmedDeadlockAndTerminationCompanionsStillRetry(bool generic, int[] numbers)
    {
        var failure = SqlFailure(numbers);
        var receipt = new object();
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var policy = Policy((delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var result = await Execute(policy, generic, _ =>
        {
            attempts++;
            return attempts == 1 ? Task.FromException<object>(failure) : Task.FromResult(receipt);
        });

        Assert.Equal(2, attempts);
        Assert.Equal(TimeSpan.FromMilliseconds(10), Assert.Single(delays));
        if (generic) Assert.Same(receipt, result);
        else Assert.Null(result);
        Assert.Equal(numbers, failure.Errors.Cast<SqlError>().Select(error => error.Number));
    }

    [Theory]
    [MemberData(nameof(NonLeadingDeadlocks))]
    public async Task DefaultDetector_DoesNotBroadenTheExistingFirstErrorBoundary(bool generic, int[] numbers)
    {
        var failure = SqlFailure(numbers);
        var attempts = 0;
        var delays = 0;
        var policy = Policy((_, _) =>
        {
            delays++;
            return Task.CompletedTask;
        });

        var actual = await Record.ExceptionAsync(() => Execute(policy, generic, _ =>
        {
            attempts++;
            return attempts == 1 ? Task.FromException<object>(failure) : Task.FromResult(new object());
        }));

        Assert.Same(failure, actual);
        Assert.Equal(1, attempts);
        Assert.Equal(0, delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultDetector_MixedFailureAfterConfirmedRetryStopsWithThatExactFailure(bool generic)
    {
        var first = SqlFailure(1205, 3621);
        var terminal = SqlFailure(1205, 3621, -2);
        var attempts = 0;
        var delays = 0;
        var policy = Policy((_, _) =>
        {
            delays++;
            return Task.CompletedTask;
        });

        var actual = await Record.ExceptionAsync(() => Execute(policy, generic, _ =>
        {
            attempts++;
            return attempts < 3
                ? Task.FromException<object>(attempts == 1 ? first : terminal)
                : Task.FromResult(new object());
        }));

        Assert.Same(terminal, actual);
        Assert.Equal(2, attempts);
        Assert.Equal(1, delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultDetector_ConfirmedDeadlocksRetainExhaustionAndExactLastException(bool generic)
    {
        var failures = new[] { SqlFailure(1205), SqlFailure(1205, 3621), SqlFailure(1205, 1205, 3621) };
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var policy = Policy((delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var actual = await Record.ExceptionAsync(() => Execute(policy, generic,
            _ => Task.FromException<object>(failures[attempts++])));

        Assert.Same(failures[2], actual);
        Assert.Equal(3, attempts);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20) }, delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultDetector_CancellationStillPreventsNextConfirmedAttempt(bool generic)
    {
        using var caller = new CancellationTokenSource();
        var attempts = 0;
        var delays = 0;
        var policy = Policy((_, token) =>
        {
            Assert.Equal(caller.Token, token);
            delays++;
            caller.Cancel();
            return Task.FromCanceled(token);
        });

        var actual = await Record.ExceptionAsync(() => Execute(policy, generic, _ =>
        {
            attempts++;
            return Task.FromException<object>(SqlFailure(1205, 3621));
        }, caller.Token));

        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(actual).CancellationToken);
        Assert.Equal(1, attempts);
        Assert.Equal(1, delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultDetector_DoesNotSearchWrappedErrorsOrMessages(bool generic)
    {
        var failure = new InvalidOperationException("1205 deadlock victim", SqlFailure(1205));
        var attempts = 0;
        var policy = Policy((_, _) => throw new InvalidOperationException("unexpected-delay"));

        var actual = await Record.ExceptionAsync(() => Execute(policy, generic, _ =>
        {
            attempts++;
            return Task.FromException<object>(failure);
        }));

        Assert.Same(failure, actual);
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultDetector_RejectedMixedBundleDoesNotEmitRetryOrExhaustionMetrics(bool generic)
    {
        var measurements = new ConcurrentQueue<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is AgentDiagnostics.SqlDeadlockRetryMetricName or
                    AgentDiagnostics.SqlDeadlockRetryDelayMetricName or
                    AgentDiagnostics.SqlDeadlockExhaustionMetricName)
            {
                owner.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) => measurements.Enqueue(instrument.Name));
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => measurements.Enqueue(instrument.Name));
        listener.Start();
        var failure = SqlFailure(1205, 64);
        var attempts = 0;
        var policy = Policy((_, _) => Task.CompletedTask);

        var actual = await Record.ExceptionAsync(() => Execute(policy, generic, _ =>
        {
            attempts++;
            return Task.FromException<object>(failure);
        }));
        listener.RecordObservableInstruments();

        Assert.Same(failure, actual);
        Assert.Empty(measurements);
        Assert.Equal(1, attempts);
    }

    private static SqlServerDeadlockRetryPolicy Policy(Func<TimeSpan, CancellationToken, Task> delayAsync) => new(
        maximumAttempts: 3,
        initialDelay: TimeSpan.FromMilliseconds(10),
        maximumDelay: TimeSpan.FromMilliseconds(100),
        maximumJitter: TimeSpan.Zero,
        delayAsync: delayAsync);

    private static async Task<object?> Execute(
        SqlServerDeadlockRetryPolicy policy,
        bool generic,
        Func<CancellationToken, Task<object>> operation,
        CancellationToken cancellationToken = default)
    {
        if (generic)
            return await policy.ExecuteAsync(SqlServerDeadlockRetryComponent.AgentJobStore, operation, cancellationToken);

        await policy.ExecuteAsync(SqlServerDeadlockRetryComponent.AgentJobStore,
            async token => { _ = await operation(token); }, cancellationToken);
        return null;
    }

    // Managed fixtures exercise the default detector and pinned SqlClient error collection.
    // They do not assert a live server emitted these combinations or confirm a rollback.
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
            var error = errorConstructor.Invoke([number, (byte)1, (byte)13, "fixture", "opaque localized diagnostic", "fixture", 1, null]);
            add.Invoke(errors, [error]);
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
