using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class AzureKeyVaultAvailabilityOrderingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderSuccessCannotReopenReadinessAfterLaterTransientFailure(bool initiallyReady)
    {
        using var scenario = new Scenario();
        if (initiallyReady)
            await scenario.SucceedAsync();
        var older = scenario.Begin();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, "unavailable");
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => failure.Task);
        scenario.Complete(older.Pending);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => older.Task);
        scenario.AssertUnavailable(recoverable: true);
        await scenario.SucceedAsync();
        Assert.True(scenario.Authenticator.CanSign);
    }

    [Theory]
    [InlineData("exception")]
    [InlineData("signature")]
    [InlineData("identity")]
    [InlineData("algorithm")]
    public async Task PermanentFailureCannotBeClearedByOlderSuccess(string fault)
    {
        using var scenario = new Scenario();
        await scenario.SucceedAsync();
        var older = scenario.Begin();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, fault);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failure.Task);
        scenario.Complete(older.Pending);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => older.Task);
        Assert.DoesNotContain("provider-secret", exception.ToString(), StringComparison.Ordinal);
        scenario.AssertUnavailable(recoverable: false);
        Assert.All(older.Pending.ReturnedSignature!, value => Assert.Equal((byte)0, value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterTransientCannotDowngradePermanentFailure(bool cancellation)
    {
        using var scenario = new Scenario();
        using var source = new CancellationTokenSource();
        var older = scenario.Begin(source.Token);
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, "exception");
        await Assert.ThrowsAsync<InvalidOperationException>(() => failure.Task);
        if (cancellation)
            source.Cancel();
        scenario.Complete(older.Pending, cancellation ? "cancel" : "unavailable");
        if (cancellation)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => older.Task);
        else
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => older.Task);
        scenario.AssertUnavailable(recoverable: false);
    }

    [Fact]
    public async Task NewCallAfterPermanentFailureDoesNotReachProvider()
    {
        using var scenario = new Scenario();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, "exception");
        await Assert.ThrowsAsync<InvalidOperationException>(() => failure.Task);
        var calls = scenario.Calls;
        var later = scenario.Authenticator.SignAsync(Scenario.Domain, Scenario.Subject, CancellationToken.None).AsTask();
        // Settle a mistakenly admitted request before asserting, including on the red implementation.
        if (scenario.Pending.TryDequeue(out var pending))
            scenario.Complete(pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => later);
        Assert.Equal(calls, scenario.Calls);
        scenario.AssertUnavailable(recoverable: false);
    }

    [Fact]
    public async Task CancelledNonCooperativeResultCannotPublishOrRestoreAvailability()
    {
        using var scenario = new Scenario();
        using var source = new CancellationTokenSource();
        var operation = scenario.Begin(source.Token);
        source.Cancel();
        scenario.Complete(operation.Pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.Task);
        scenario.AssertUnavailable(recoverable: true);
        Assert.All(operation.Pending.ReturnedSignature!, value => Assert.Equal((byte)0, value));
    }

    [Fact]
    public async Task ConcurrentSuccessesInSameFailureGenerationRemainValid()
    {
        using var scenario = new Scenario();
        var first = scenario.Begin();
        var second = scenario.Begin();
        scenario.Complete(second.Pending);
        Assert.True(scenario.Verify(await second.Task.WaitAsync(TimeSpan.FromSeconds(5))));
        scenario.Complete(first.Pending);
        Assert.True(scenario.Verify(await first.Task.WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.True(scenario.Authenticator.CanSign);
        Assert.False(scenario.Authenticator.RequiresRecoveryProbe);
    }

    [Fact]
    public async Task FreshOperationAfterTransientRecovers()
    {
        using var scenario = new Scenario();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, "unavailable");
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => failure.Task);
        scenario.AssertUnavailable(recoverable: true);
        await scenario.SucceedAsync();
        Assert.True(scenario.Authenticator.CanSign);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("length")]
    public async Task AdditionalMalformedResultsLatchPermanentFailure(string fault)
    {
        using var scenario = new Scenario();
        await scenario.SucceedAsync();
        var operation = scenario.Begin();
        scenario.Complete(operation.Pending, fault);
        await Assert.ThrowsAsync<InvalidOperationException>(() => operation.Task);
        scenario.AssertUnavailable(recoverable: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedFailuresInvalidateOutstandingRecoveryEvenWhileAlreadyUnavailable(bool initiallyReady)
    {
        using var scenario = new Scenario();
        if (initiallyReady)
            await scenario.SucceedAsync();
        var firstFailure = scenario.Begin();
        scenario.Complete(firstFailure.Pending, "unavailable");
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => firstFailure.Task);
        var recovery = scenario.Begin();
        var secondFailure = scenario.Begin();
        scenario.Complete(secondFailure.Pending, "unavailable");
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => secondFailure.Task);
        scenario.Complete(recovery.Pending);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => recovery.Task);
        scenario.AssertUnavailable(recoverable: true);
        await scenario.SucceedAsync();
    }

    [Fact]
    public async Task StaleSuccessAfterFreshRecoveryDoesNotDrainRecoveredInstance()
    {
        using var scenario = new Scenario();
        var stale = scenario.Begin();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, "unavailable");
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => failure.Task);
        await scenario.SucceedAsync();
        scenario.Complete(stale.Pending);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => stale.Task);
        Assert.True(scenario.Authenticator.CanSign);
        Assert.False(scenario.Authenticator.RequiresRecoveryProbe);
    }

    [Fact]
    public async Task OlderFailureCompletingAfterHealthySuccessDrainsAgain()
    {
        using var scenario = new Scenario();
        var failure = scenario.Begin();
        await scenario.SucceedAsync();
        scenario.Complete(failure.Pending, "unavailable");
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => failure.Task);
        scenario.AssertUnavailable(recoverable: true);
        await scenario.SucceedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentFaultWinsOverManyInflightResults(bool reverseOrder)
    {
        using var scenario = new Scenario();
        using var cancellation = new CancellationTokenSource();
        await scenario.SucceedAsync();
        var inflight = Enumerable.Range(0, 12).Select(_ => scenario.Begin(cancellation.Token)).ToArray();
        var permanent = scenario.Begin();
        scenario.Complete(permanent.Pending, "signature");
        await Assert.ThrowsAsync<InvalidOperationException>(() => permanent.Task);
        cancellation.Cancel();
        foreach (var index in reverseOrder ? Enumerable.Range(0, 12).Reverse() : Enumerable.Range(0, 12))
            scenario.Complete(inflight[index].Pending, index % 3 == 0 ? "valid" : index % 3 == 1 ? "unavailable" : "cancel");
        foreach (var operation in inflight)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.Task);
        scenario.AssertUnavailable(recoverable: false);
    }

    [Fact]
    public async Task PrecancelledCallDoesNotInvokeProviderOrDrainHealthyInstance()
    {
        using var scenario = new Scenario();
        await scenario.SucceedAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var calls = scenario.Calls;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scenario.Authenticator.SignAsync(
            Scenario.Domain, Scenario.Subject, cancellation.Token).AsTask());
        Assert.Equal(calls, scenario.Calls);
        Assert.True(scenario.Authenticator.CanSign);
    }

    [Fact]
    public async Task RejectedInputCannotResetPermanentFault()
    {
        using var scenario = new Scenario();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, "exception");
        await Assert.ThrowsAsync<InvalidOperationException>(() => failure.Task);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => scenario.Authenticator.SignAsync(
            string.Empty, Scenario.Subject, CancellationToken.None).AsTask());
        Assert.Equal(1, scenario.Calls);
        scenario.AssertUnavailable(recoverable: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviouslyPublishedReceiptRemainsVerifiableDuringProviderOutage(bool permanent)
    {
        using var scenario = new Scenario();
        var issued = scenario.Begin();
        scenario.Complete(issued.Pending);
        var receipt = await issued.Task;
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, permanent ? "exception" : "unavailable");
        if (permanent)
            await Assert.ThrowsAsync<InvalidOperationException>(() => failure.Task);
        else
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => failure.Task);
        scenario.AssertUnavailable(recoverable: !permanent);
        Assert.True(scenario.Verify(receipt));
    }

    [Fact]
    public async Task DisposedAuthenticatorCannotPublishLateResult()
    {
        using var scenario = new Scenario();
        var operation = scenario.Begin();
        scenario.Authenticator.Dispose();
        scenario.Complete(operation.Pending);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => operation.Task);
        scenario.AssertUnavailable(recoverable: false);
        Assert.All(operation.Pending.ReturnedSignature!, value => Assert.Equal((byte)0, value));
    }

    [Fact]
    public async Task AvailabilityMetricDoesNotCountStaleResultAsRecovery()
    {
        using var scenario = new Scenario();
        var states = new ConcurrentQueue<string>();
        using var listener = Listen(states.Enqueue);
        await scenario.SucceedAsync();
        var stale = scenario.Begin();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, "unavailable");
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => failure.Task);
        scenario.Complete(stale.Pending);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => stale.Task);
        Assert.Equal(["available", "unavailable"], states.ToArray());
        await scenario.SucceedAsync();
        Assert.Equal(["available", "unavailable", "available"], states.ToArray());
    }

    [Fact]
    public async Task MetricCallbackCannotHoldAvailabilityStateLock()
    {
        using var scenario = new Scenario();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = Listen(state =>
        {
            if (state == "available")
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        var committed = scenario.Begin();
        scenario.Complete(committed.Pending);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Execute on a different worker: a callback holding the state lock would block admission.
            var fail = Task.Run(async () =>
            {
                var operation = scenario.Begin();
                scenario.Complete(operation.Pending, "unavailable");
                await operation.Task;
            });
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() =>
                fail.WaitAsync(TimeSpan.FromSeconds(5)));
            scenario.AssertUnavailable(recoverable: true);
        }
        finally
        {
            release.Set();
        }
        // This result was committed before the later fault; an already committed result is not recalled.
        Assert.True(scenario.Verify(await committed.Task.WaitAsync(TimeSpan.FromSeconds(5))));
    }

    [Fact]
    public async Task ThrowingMetricListenerCannotAlterPermanentLatch()
    {
        using var scenario = new Scenario();
        using var listener = Listen(_ => throw new InvalidOperationException("listener-secret"));
        await scenario.SucceedAsync();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, "exception");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => failure.Task);
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
        scenario.AssertUnavailable(recoverable: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualBoundedPossessionProbeCannotReopenAfterConcurrentFault(bool permanent)
    {
        using var scenario = new Scenario();
        using var boundary = scenario.CreateBoundary();
        var probe = DeveloperReceiptAuthenticationPossessionProbe.ExecuteAsync(boundary, CancellationToken.None);
        var probePending = await scenario.TakePendingAsync();
        var failure = scenario.Begin();
        scenario.Complete(failure.Pending, permanent ? "exception" : "unavailable");
        if (permanent)
            await Assert.ThrowsAsync<InvalidOperationException>(() => failure.Task);
        else
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => failure.Task);
        scenario.Complete(probePending);
        if (permanent)
            await Assert.ThrowsAsync<InvalidOperationException>(() => probe.WaitAsync(TimeSpan.FromSeconds(5)));
        else
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => probe.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(boundary.CanSign);
        Assert.Equal(!permanent, boundary.RequiresProviderRecoveryProbe);
        if (!permanent)
        {
            var freshProbe = DeveloperReceiptAuthenticationPossessionProbe.ExecuteAsync(boundary, CancellationToken.None);
            scenario.Complete(await scenario.TakePendingAsync());
            await freshProbe.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(boundary.CanSign);
            Assert.False(boundary.RequiresProviderRecoveryProbe);
        }
    }

    private static MeterListener Listen(Action<string> record)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name == "coding_agent.developer_receipt_signing.provider_availability_transitions")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var values = tags.ToArray();
            record(values.Length == 1 && values[0].Key == "state" ? values[0].Value?.ToString() ?? "null" : "invalid-tags");
        });
        listener.Start();
        return listener;
    }

    private sealed class Scenario : IDisposable
    {
        internal const string Domain = "developer-command/v3";
        internal static readonly byte[] Subject = Encoding.UTF8.GetBytes("availability-ordering-subject");
        private readonly DeveloperReceiptAuthenticationTestFixture _fixture = new();
        private readonly ConcurrentBag<PendingOperation> _all = [];
        private readonly SemaphoreSlim _pendingReady = new(0);
        private readonly string _privateKeyPem;
        private readonly string _keyUri;
        private int _calls;

        public Scenario()
        {
            var key = _fixture.CreateKey("azure-ordering");
            _privateKeyPem = key.PrivateKeyPem;
            var options = _fixture.CreateAzureOptions(key, 1, 1,
                new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
            _keyUri = options.AzureKeyVaultKeyUri;
            var verifier = EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(
                options, options.AzureSigningKeyId, new FixedTimeProvider());
            var signer = new DelegateDigestSigner((digest, token) =>
            {
                var pending = new PendingOperation(digest.ToArray(), token);
                _all.Add(pending);
                Pending.Enqueue(pending);
                _pendingReady.Release();
                Interlocked.Increment(ref _calls);
                return new ValueTask<AzureKeyVaultSignResult>(pending.Completion.Task);
            });
            Authenticator = new AzureKeyVaultDeveloperReceiptAuthenticator(
                verifier, signer, options.AzureKeyVaultKeyUri, options.AzureSigningKeyId);
        }

        public AzureKeyVaultDeveloperReceiptAuthenticator Authenticator { get; }
        public ConcurrentQueue<PendingOperation> Pending { get; } = new();
        public int Calls => Volatile.Read(ref _calls);

        public (Task<DeveloperReceiptAuthentication> Task, PendingOperation Pending) Begin(
            CancellationToken token = default)
        {
            var task = Authenticator.SignAsync(Domain, Subject, token).AsTask();
            Assert.True(_pendingReady.Wait(0));
            Assert.True(Pending.TryDequeue(out var pending));
            return (task, pending!);
        }

        public async Task<PendingOperation> TakePendingAsync()
        {
            Assert.True(await _pendingReady.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(Pending.TryDequeue(out var pending));
            return pending!;
        }

        public BoundedDeveloperReceiptAuthenticator CreateBoundary() => new(
            Authenticator, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), 4, TimeSpan.FromSeconds(1),
            NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance);

        public void Complete(PendingOperation pending, string kind = "valid")
        {
            if (kind == "unavailable")
                pending.Completion.SetException(new DeveloperReceiptAuthenticationProviderUnavailableException());
            else if (kind == "cancel")
                pending.Completion.SetException(new OperationCanceledException(pending.Token));
            else if (kind == "exception")
                pending.Completion.SetException(new InvalidOperationException("provider-secret"));
            else if (kind == "null")
                pending.Completion.SetResult(null!);
            else
            {
                using var key = ECDsa.Create();
                key.ImportFromPem(_privateKeyPem);
                var signature = kind switch
                {
                    "signature" => new byte[64],
                    "length" => new byte[63],
                    _ => key.SignHash(pending.Digest, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                };
                pending.ReturnedSignature = signature;
                pending.Completion.SetResult(new AzureKeyVaultSignResult(
                    kind == "identity" ? "https://other.vault.azure.net/keys/other/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" : _keyUri,
                    kind == "algorithm" ? "RS256" : AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                    signature));
            }
        }

        public async Task SucceedAsync()
        {
            var operation = Begin();
            Complete(operation.Pending);
            Assert.True(Verify(await operation.Task.WaitAsync(TimeSpan.FromSeconds(5))));
        }

        public bool Verify(DeveloperReceiptAuthentication authentication) =>
            Authenticator.Verify(Domain, authentication, Subject);

        public void AssertUnavailable(bool recoverable)
        {
            Assert.False(Authenticator.CanSign);
            Assert.Equal(DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
                Authenticator.GetRuntimeStatus().Condition);
            Assert.Equal(recoverable, Authenticator.RequiresRecoveryProbe);
        }

        public void Dispose()
        {
            foreach (var pending in _all)
            {
                pending.Completion.TrySetCanceled();
                CryptographicOperations.ZeroMemory(pending.Digest);
            }
            Authenticator.Dispose();
            _fixture.Dispose();
            _pendingReady.Dispose();
        }
    }

    private sealed class PendingOperation(byte[] digest, CancellationToken token)
    {
        public byte[] Digest { get; } = digest;
        public CancellationToken Token { get; } = token;
        public byte[]? ReturnedSignature { get; set; }
        public TaskCompletionSource<AzureKeyVaultSignResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class DelegateDigestSigner(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<AzureKeyVaultSignResult>> sign) : IAzureKeyVaultDigestSigner
    {
        public ValueTask<AzureKeyVaultSignResult> SignDigestAsync(ReadOnlyMemory<byte> digest, CancellationToken token) =>
            sign(digest, token);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DeveloperReceiptAuthenticationTestFixture.NowUtc;
    }
}
