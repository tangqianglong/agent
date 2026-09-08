using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerReadConcurrencyAdmissionTests
{
    // An invalid keyword fails in the SqlConnection constructor, before DNS/socket/provider I/O.
    private const string Connection = "Server=unopened.invalid;Database=NoDatabaseAccess;Integrated Security=true;Unrecognized532=prevent-io";
    private static readonly Guid JobId = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");
    private static readonly AgentResourceOwner Owner = new(new string('a', 64), new string('b', 64));
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(90);

    public static TheoryData<string> Routes => new()
    {
        "full", "startup", "job", "events", "page", "owned-page",
        "claim-next", "begin-decision", "claim-decision", "claim-next-decision"
    };

    [Fact]
    public void Defaults_AreFiniteAndIndependentOfPayloadAndWorkerLimits()
    {
        var options = new AgentJobOptions();
        Assert.Equal(4, options.MaxConcurrentSqlPayloadReads);
        Assert.Equal(64, AgentJobOptions.MaximumConfiguredConcurrentSqlPayloadReads);
        Assert.Equal(64_000_000, options.MaxReadPayloadUtf8Bytes);
        Assert.Equal(2, options.MaxConcurrentJobs);
        Assert.Equal(4, Gate(Store(Configuration())).MaximumConcurrentReads);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65)]
    [InlineData(int.MaxValue)]
    public void InvalidLimits_FailAtConstructionWithoutSqlOrFilesystemAccess(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SqlAgentJobReadAdmissionGate(limit));
        foreach (var readOnly in new[] { false, true })
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() => Store(Configuration(limit), readOnly: readOnly));
            Assert.Equal("options", error.ParamName);
            Assert.Contains("MaxConcurrentSqlPayloadReads", error.Message, StringComparison.Ordinal);
            Assert.Null(error.ActualValue);
            var explicitError = Assert.Throws<ArgumentOutOfRangeException>(() => Store(Configuration(1),
                new AgentJobOptions { MaxConcurrentSqlPayloadReads = limit }, readOnly));
            Assert.Equal(error.Message, explicitError.Message);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public void ValidLimits_AreCapturedByWritableAndReadOnlyStores(int limit)
    {
        foreach (var readOnly in new[] { false, true })
        {
            var gate = Gate(Store(Configuration(limit), readOnly: readOnly));
            Assert.Equal(limit, gate.MaximumConcurrentReads);
            Assert.Equal(0, gate.ActiveCount);
        }
    }

    [Fact]
    public void ExplicitOptionsTakePrecedenceAndLaterOptionsOrConfigurationMutationCannotResizeGate()
    {
        var configuration = Configuration(1);
        var options = new AgentJobOptions { MaxConcurrentSqlPayloadReads = 2 };
        var gate = Gate(Store(configuration, options));
        options.MaxConcurrentSqlPayloadReads = 64;
        configuration["AgentJobs:MaxConcurrentSqlPayloadReads"] = "64";
        using var first = gate.Acquire(CancellationToken.None);
        using var second = gate.Acquire(CancellationToken.None);
        Assert.Equal(2, gate.MaximumConcurrentReads);
        AssertCapacity(gate);
        Assert.Equal(64, Gate(Store(configuration)).MaximumConcurrentReads);
    }

    [Fact]
    public void ConfigurationValuesAreCapturedOnce()
    {
        var configuration = Configuration(1);
        var gate = Gate(Store(configuration));
        configuration["AgentJobs:MaxConcurrentSqlPayloadReads"] = "64";
        using var lease = gate.Acquire(CancellationToken.None);
        Assert.Equal(1, gate.MaximumConcurrentReads);
        AssertCapacity(gate);
    }

    [Fact]
    public void IndependentStoresDoNotShareCapacityOrReleaseEachOthersLeases()
    {
        var first = Gate(Store(Configuration(1)));
        var second = Gate(Store(Configuration(1)));
        using var firstLease = first.Acquire(CancellationToken.None);
        using var secondLease = second.Acquire(CancellationToken.None);
        AssertCapacity(first);
        AssertCapacity(second);
        firstLease.Dispose();
        Assert.Equal(0, first.ActiveCount);
        Assert.Equal(1, second.ActiveCount);
        AssertCapacity(second);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(64)]
    public void ExactCapacityRejectsSynchronouslyWithoutQueueAndRecovers(int limit)
    {
        var gate = new SqlAgentJobReadAdmissionGate(limit);
        var leases = Enumerable.Range(0, limit).Select(_ => gate.Acquire(CancellationToken.None)).ToArray();
        try
        {
            Assert.Equal(limit, gate.ActiveCount);
            for (var i = 0; i < 100; i++) AssertCapacity(gate);
            leases[0].Dispose();
            Assert.Equal(limit - 1, gate.ActiveCount);
            using var replacement = gate.Acquire(CancellationToken.None);
            AssertCapacity(gate);
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
        AssertRecovered(gate);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(64)]
    public async Task ParallelContendersNeverOversubscribeAndAllReservationsRecover(int limit)
    {
        var gate = new SqlAgentJobReadAdmissionGate(limit);
        for (var wave = 0; wave < 5; wave++)
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var leases = new ConcurrentBag<IDisposable>();
            var rejected = 0;
            var contenders = Enumerable.Range(0, 256).Select(_ => Task.Run(async () =>
            {
                await start.Task;
                try { leases.Add(gate.Acquire(CancellationToken.None)); }
                catch (InvalidOperationException error)
                {
                    Assert.Equal(SqlAgentJobReadAdmissionGate.CapacityError, error.Message);
                    Interlocked.Increment(ref rejected);
                }
            })).ToArray();
            start.SetResult();
            try
            {
                // Hold every successful lease until ALL contenders finish; no scheduler-dependent sleeps.
                await Task.WhenAll(contenders);
                Assert.Equal(limit, leases.Count);
                Assert.Equal(limit, gate.ActiveCount);
                Assert.Equal(256 - limit, rejected);
            }
            finally
            {
                foreach (var lease in leases) lease.Dispose();
            }
            AssertRecovered(gate);
        }
    }

    [Fact]
    public async Task ConcurrentRepeatedDisposalReleasesExactlyOnce()
    {
        var gate = new SqlAgentJobReadAdmissionGate(1);
        var lease = gate.Acquire(CancellationToken.None);
        await Task.WhenAll(Enumerable.Range(0, 128).Select(_ => Task.Run(lease.Dispose)));
        AssertRecovered(gate);
        using var fresh = gate.Acquire(CancellationToken.None);
        lease.Dispose();
        Assert.Equal(1, gate.ActiveCount);
        AssertCapacity(gate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreCancelledAdmissionPreservesTokenAndNeverChangesCounters(bool full)
    {
        var gate = new SqlAgentJobReadAdmissionGate(1);
        using var held = full ? gate.Acquire(CancellationToken.None) : null;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() => gate.Acquire(cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(full ? 1 : 0, gate.ActiveCount);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("body-failure")]
    [InlineData("cancelled")]
    [InlineData("dispose-failure")]
    public async Task LeaseScopeReleasesAfterBodyAndAsynchronousResourceDisposal(string outcome)
    {
        var gate = new SqlAgentJobReadAdmissionGate(1);
        using var cancellation = new CancellationTokenSource();
        var bodyFailure = new IOException("fixture-body");
        var disposalFailure = new IOException("fixture-disposal");
        var resource = new ControlledAsyncResource(outcome == "dispose-failure" ? disposalFailure : null);
        async Task Execute()
        {
            using var lease = gate.Acquire(cancellation.Token);
            await using var ownedResource = resource;
            Assert.Equal(1, gate.ActiveCount);
            if (outcome == "body-failure") throw bodyFailure;
            if (outcome == "cancelled")
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
        }
        var operation = Execute();
        try
        {
            await resource.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(operation.IsCompleted);
            Assert.Equal(1, gate.ActiveCount);
            AssertCapacity(gate);
        }
        finally { resource.AllowDisposal.SetResult(); }
        if (outcome == "success") await operation;
        else if (outcome == "cancelled")
            Assert.Equal(cancellation.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation)).CancellationToken);
        else
            Assert.Same(outcome == "body-failure" ? bodyFailure : disposalFailure,
                await Assert.ThrowsAsync<IOException>(() => operation));
        Assert.Equal(1, resource.DisposalCalls);
        AssertRecovered(gate);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryPublicPayloadRouteRejectsSharedSaturationBeforeConnectionConstruction(string route)
    {
        var store = Store(Configuration(1));
        var gate = Gate(store);
        using var held = gate.Acquire(CancellationToken.None);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke(store, route, CancellationToken.None));
        Assert.Equal(SqlAgentJobReadAdmissionGate.CapacityError, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(1, gate.ActiveCount);
        held.Dispose();
        await AssertParserFailureAndRecovery(store, route);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryPublicPayloadRouteReleasesPermitAfterLocalConnectionConstructionFailure(string route)
    {
        var store = Store(Configuration(1));
        await AssertParserFailureAndRecovery(store, route);
        await AssertParserFailureAndRecovery(store, route);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryPublicPayloadRouteHonorsCancellationBeforeConnectionConstruction(string route)
    {
        var store = Store(Configuration(1));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Invoke(store, route, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertRecovered(Gate(store));
    }

    [Theory]
    [InlineData("full")]
    [InlineData("startup")]
    [InlineData("job")]
    [InlineData("events")]
    [InlineData("page")]
    [InlineData("owned-page")]
    public async Task ReadOnlyStorePayloadRoutesUseTheSameAdmissionPolicy(string route)
    {
        var store = Store(Configuration(1), readOnly: true);
        using var held = Gate(store).Acquire(CancellationToken.None);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke(store, route, CancellationToken.None));
        Assert.Equal(SqlAgentJobReadAdmissionGate.CapacityError, error.Message);
        held.Dispose();
        await AssertParserFailureAndRecovery(store, route);
    }

    [Theory]
    [InlineData("claim-next")]
    [InlineData("begin-decision")]
    [InlineData("claim-decision")]
    [InlineData("claim-next-decision")]
    public async Task ReadOnlyMutationDenialStillPrecedesCapacityRejection(string route)
    {
        var store = Store(Configuration(1), readOnly: true);
        var baseline = await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke(store, route, CancellationToken.None));
        using var held = Gate(store).Acquire(CancellationToken.None);
        var full = await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke(store, route, CancellationToken.None));
        Assert.Equal(baseline.Message, full.Message);
        Assert.NotEqual(SqlAgentJobReadAdmissionGate.CapacityError, full.Message);
        Assert.Equal(1, Gate(store).ActiveCount);
    }

    [Fact]
    public async Task ExistingArgumentValidationPrecedesCapacityRejection()
    {
        var store = Store(Configuration(1));
        using var held = Gate(store).Acquire(CancellationToken.None);
        var ct = CancellationToken.None;
        Assert.Equal("maxCount", (await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.LoadEventPageAsync(JobId, 0, 0, ct))).ParamName);
        Assert.Equal("owner", (await Assert.ThrowsAsync<ArgumentNullException>(() => store.LoadEventPageAsync(JobId, 0, 1, null!, ct))).ParamName);
        Assert.Equal("maxCount", (await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.LoadEventPageAsync(JobId, 0, 0, Owner, ct))).ParamName);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.TryClaimNextAsync("", Duration, ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.TryClaimNextAsync("worker532", TimeSpan.Zero, ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.TryBeginDecisionAsync(null!, "worker532", Duration, ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.TryBeginDecisionAsync(Snapshot(), "", Duration, ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.TryClaimDecisionAsync(JobId, "", Duration, ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.TryClaimNextDecisionAsync("worker532", TimeSpan.Zero, ct));
        Assert.Equal(1, Gate(store).ActiveCount);
    }

    [Fact]
    public void SourceScopesAcquireOnceBeforeConnectionAndRetainLeaseThroughProviderDisposal()
    {
        // Supplementary wiring check; the controlled async resource above is NOT a live SQL fixture.
        var root = Directory.GetParent(Path.GetDirectoryName(SqlServerAgentJobStoreDatabase.FindSchemaScript())!)!.FullName;
        var source = File.ReadAllText(Path.Combine(root, "src", "CodingAgent.Api", "Jobs", "SqlServerAgentJobStore.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);
        const string declaration = "using var payloadReadLease = _payloadReadAdmission.Acquire(cancellationToken);";
        var matches = Regex.Matches(source, Regex.Escape(declaration));
        Assert.Equal(8, matches.Count);
        foreach (Match match in matches)
        {
            Assert.StartsWith(declaration + "\n        await using var connection = await OpenConnectionAsync(cancellationToken);", source[match.Index..], StringComparison.Ordinal);
        }
        foreach (var signature in new[]
        {
            "private async Task<IReadOnlyList<AgentJobEvent>> LoadEventsAfterAsync(",
            "private async Task<IReadOnlyList<AgentJobEvent>> LoadRecentEventsAsync(",
            "internal async Task<IReadOnlyList<AgentJobEvent>> ReadEventBatchAsync(",
            "private async Task<AgentJobLease> MaterializeClaimedLeaseAsync("
        })
        {
            var start = source.IndexOf("    " + signature, StringComparison.Ordinal);
            Assert.True(start >= 0, signature);
            var next = Regex.Match(source[(start + 4 + signature.Length)..], @"\n    (?:public|private|internal) ");
            Assert.True(next.Success);
            Assert.DoesNotContain("_payloadReadAdmission", source.Substring(start, 4 + signature.Length + next.Index), StringComparison.Ordinal);
        }
    }

    private static async Task AssertParserFailureAndRecovery(SqlServerAgentJobStore store, string route)
    {
        var sentinel = Assert.Throws<ArgumentException>(() => new SqlConnection(Connection));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Invoke(store, route, CancellationToken.None));
        Assert.Equal(sentinel.Message, error.Message);
        AssertRecovered(Gate(store));
    }

    private static void AssertCapacity(SqlAgentJobReadAdmissionGate gate)
    {
        var error = Assert.Throws<InvalidOperationException>(() => gate.Acquire(CancellationToken.None));
        Assert.Equal(SqlAgentJobReadAdmissionGate.CapacityError, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(gate.MaximumConcurrentReads, gate.ActiveCount);
    }

    private static void AssertRecovered(SqlAgentJobReadAdmissionGate gate)
    {
        Assert.Equal(0, gate.ActiveCount);
        using (gate.Acquire(CancellationToken.None)) Assert.Equal(1, gate.ActiveCount);
        Assert.Equal(0, gate.ActiveCount);
    }

    private static Task Invoke(SqlServerAgentJobStore store, string route, CancellationToken ct) => route switch
    {
        "full" => store.LoadAsync(ct),
        "startup" => store.LoadStartupAsync(ct),
        "job" => store.LoadJobAsync(JobId, ct),
        "events" => store.LoadEventsAsync(JobId, 0, ct),
        "page" => store.LoadEventPageAsync(JobId, 0, 10, ct),
        "owned-page" => store.LoadEventPageAsync(JobId, 0, 10, Owner, ct),
        "claim-next" => store.TryClaimNextAsync("worker532", Duration, ct),
        "begin-decision" => store.TryBeginDecisionAsync(Snapshot(), "worker532", Duration, ct),
        "claim-decision" => store.TryClaimDecisionAsync(JobId, "worker532", Duration, ct),
        "claim-next-decision" => store.TryClaimNextDecisionAsync("worker532", Duration, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(route))
    };

    private static AgentJobSnapshot Snapshot() => new(new AgentRunJob
    {
        JobId = JobId,
        Request = new AgentRunRequest { Task = "healthy", ProjectPath = "workspace", SourceIdentity = "source", ResourceOwner = Owner },
        Status = AgentJobStatus.ApprovalIntegrating,
        Attempt = 1,
        CreatedAt = DateTimeOffset.Parse("2026-09-08T00:00:00Z", CultureInfo.InvariantCulture)
    }, [])
    { Owner = Owner };

    private static SqlAgentJobReadAdmissionGate Gate(SqlServerAgentJobStore store) =>
        Assert.IsType<SqlAgentJobReadAdmissionGate>(typeof(SqlServerAgentJobStore)
            .GetField("_payloadReadAdmission", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store));

    private static IConfigurationRoot Configuration(int? limit = null) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:CodingAgent"] = Connection,
        ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false",
        ["AgentJobs:MaxConcurrentSqlPayloadReads"] = (limit ?? AgentJobOptions.DefaultMaxConcurrentSqlPayloadReads).ToString(CultureInfo.InvariantCulture)
    }).Build();

    private static SqlServerAgentJobStore Store(IConfiguration configuration, AgentJobOptions? options = null, bool readOnly = false)
    {
        var legacy = new FileAgentJobStore(Path.Combine(Path.GetTempPath(), "sql-admission-532-unopened"), NullLogger<FileAgentJobStore>.Instance);
        return readOnly
            ? SqlServerAgentJobStore.CreateReadOnly(configuration, legacy, NullLogger<SqlServerAgentJobStore>.Instance, options)
            : new SqlServerAgentJobStore(configuration, legacy, NullLogger<SqlServerAgentJobStore>.Instance,
                new AgentDeploymentRouteIdentity(AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion, new string('a', 64)), options);
    }

    private sealed class ControlledAsyncResource(Exception? failure) : IAsyncDisposable
    {
        public TaskCompletionSource DisposalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DisposalCalls { get; private set; }
        public async ValueTask DisposeAsync()
        {
            DisposalCalls++;
            DisposalStarted.SetResult();
            await AllowDisposal.Task;
            if (failure is not null) throw failure;
        }
    }
}
