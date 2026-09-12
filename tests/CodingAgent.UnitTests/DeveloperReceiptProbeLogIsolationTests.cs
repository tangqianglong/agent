using System.Collections.Concurrent;
using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DeveloperReceiptProbeLogIsolationTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("io")]
    [InlineData("cancellation")]
    [InlineData("aggregate")]
    public async Task Startup_TransientOutageRemainsDrainedRegardlessOfDiagnosticFailure(string fault)
    {
        using var fixture = new ProbeFixture("unavailable");
        var logger = new FaultLogger<DeveloperReceiptAuthenticationPossessionStartupValidator>(fault);
        var validator = new DeveloperReceiptAuthenticationPossessionStartupValidator(
            fixture.Options, fixture.Boundary, logger);

        await validator.StartAsync(CancellationToken.None);

        Assert.Equal(1, fixture.Attempts);
        Assert.True(fixture.Boundary.RequiresProviderRecoveryProbe);
        AssertDrained(fixture);
        AssertLog(logger, LogLevel.Warning);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("io")]
    [InlineData("cancellation")]
    [InlineData("aggregate")]
    public async Task Startup_PermanentFailureKeepsSanitizedFailClosedException(string fault)
    {
        using var fixture = new ProbeFixture("invalid-signature");
        var logger = new FaultLogger<DeveloperReceiptAuthenticationPossessionStartupValidator>(fault);
        var validator = new DeveloperReceiptAuthenticationPossessionStartupValidator(
            fixture.Options, fixture.Boundary, logger);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            validator.StartAsync(CancellationToken.None));

        Assert.Equal("Developer receipt authentication startup possession validation failed.", exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain(FaultLogger<object>.SensitiveMarker, exception.ToString(), StringComparison.Ordinal);
        Assert.False(fixture.Boundary.RequiresProviderRecoveryProbe);
        AssertDrained(fixture);
        Assert.Equal(1, fixture.Attempts);
        AssertLog(logger, LogLevel.Critical);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("io")]
    [InlineData("cancellation")]
    [InlineData("aggregate")]
    public async Task Recovery_TransientDiagnosticFailureCannotTerminateNextPossessionAttempt(string fault)
    {
        using var fixture = new ProbeFixture("unavailable", "valid");
        var logger = new FaultLogger<DeveloperReceiptAuthenticationProviderRecoveryService>(fault, LogLevel.Warning);
        var delay = new BoundedStepDelay(2, () =>
        {
            AssertDrained(fixture);
            Assert.True(fixture.Boundary.RequiresProviderRecoveryProbe);
        });
        using var service = fixture.CreateService(logger, delay);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await delay.WaitUntilParkedAsync(service);
            Assert.Equal(2, fixture.Attempts);
            AssertReady(fixture);
            AssertLog(logger, LogLevel.Warning, LogLevel.Information);
            Assert.All(delay.Intervals, interval =>
                Assert.Equal(TimeSpan.FromSeconds(fixture.Options.ProviderProbeIntervalSeconds), interval));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("io")]
    [InlineData("cancellation")]
    [InlineData("aggregate")]
    public async Task Recovery_SuccessDiagnosticFailureIsNotAProviderFailure(string fault)
    {
        using var fixture = new ProbeFixture("valid");
        var logger = new FaultLogger<DeveloperReceiptAuthenticationProviderRecoveryService>(fault, LogLevel.Information);
        var delay = new BoundedStepDelay(2);
        using var service = fixture.CreateService(logger, delay);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await delay.WaitUntilParkedAsync(service);
            Assert.Equal(1, fixture.Attempts);
            AssertReady(fixture);
            AssertLog(logger, LogLevel.Information);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("io")]
    [InlineData("cancellation")]
    [InlineData("aggregate")]
    public async Task Recovery_PermanentDiagnosticFailurePreservesDrainAndNoRetry(string fault)
    {
        using var fixture = new ProbeFixture("invalid-signature");
        var logger = new FaultLogger<DeveloperReceiptAuthenticationProviderRecoveryService>(fault, LogLevel.Error);
        var delay = new BoundedStepDelay(3);
        using var service = fixture.CreateService(logger, delay);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await delay.WaitUntilParkedAsync(service);
            Assert.Equal(1, fixture.Attempts);
            Assert.False(fixture.Boundary.RequiresProviderRecoveryProbe);
            AssertDrained(fixture);
            AssertLog(logger, LogLevel.Error);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Startup_DisabledDoesNotProbeOrLog()
    {
        using var fixture = new ProbeFixture("valid");
        fixture.Options.Enabled = false;
        var logger = new FaultLogger<DeveloperReceiptAuthenticationPossessionStartupValidator>("aggregate");
        var validator = new DeveloperReceiptAuthenticationPossessionStartupValidator(
            fixture.Options, fixture.Boundary, logger);

        await validator.StartAsync(CancellationToken.None);
        await validator.StopAsync(CancellationToken.None);

        Assert.Equal(0, fixture.Attempts);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Startup_CallerCancellationIsNotSwallowedOrLogged()
    {
        using var fixture = new ProbeFixture("valid");
        var logger = new FaultLogger<DeveloperReceiptAuthenticationPossessionStartupValidator>("aggregate");
        var validator = new DeveloperReceiptAuthenticationPossessionStartupValidator(
            fixture.Options, fixture.Boundary, logger);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validator.StartAsync(cancellation.Token));

        Assert.Equal(0, fixture.Attempts);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Recovery_ShutdownDuringProviderCallIsNotLoggedOrRetried()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new ProbeFixture(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Cancellation was lost.");
        });
        var logger = new FaultLogger<DeveloperReceiptAuthenticationProviderRecoveryService>("aggregate");
        var delay = new BoundedStepDelay(1);
        using var service = fixture.CreateService(logger, delay);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(1, fixture.Attempts);
        Assert.Empty(logger.Entries);
        Assert.NotNull(service.ExecuteTask);
        Assert.True(service.ExecuteTask.IsCompleted);
        Assert.False(service.ExecuteTask.IsFaulted);
        AssertDrained(fixture);
    }

    [Fact]
    public async Task Recovery_DisabledDoesNotProbeDelayOrLog()
    {
        using var fixture = new ProbeFixture("valid");
        fixture.Options.Enabled = false;
        var logger = new FaultLogger<DeveloperReceiptAuthenticationProviderRecoveryService>("aggregate");
        var delay = new BoundedStepDelay(0);
        using var service = fixture.CreateService(logger, delay);
        await service.StartAsync(CancellationToken.None);
        try
        {
            Assert.NotNull(service.ExecuteTask);
            await service.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, fixture.Attempts);
            Assert.Empty(delay.Intervals);
            Assert.Empty(logger.Entries);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private static void AssertDrained(ProbeFixture fixture)
    {
        Assert.False(fixture.Boundary.CanSign);
        Assert.Equal(DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
            fixture.Boundary.GetRuntimeStatus().Condition);
    }

    private static void AssertReady(ProbeFixture fixture)
    {
        Assert.True(fixture.Boundary.CanSign);
        Assert.False(fixture.Boundary.RequiresProviderRecoveryProbe);
        Assert.Equal(DeveloperReceiptAuthenticationRuntimeCondition.Ready,
            fixture.Boundary.GetRuntimeStatus().Condition);
    }

    private static void AssertLog<T>(FaultLogger<T> logger, params LogLevel[] levels)
    {
        Assert.Equal(levels, logger.Entries.Select(entry => entry.Level));
        Assert.All(logger.Entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.StartsWith("Developer receipt authentication", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(FaultLogger<object>.SensitiveMarker, entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("https://", entry.Message, StringComparison.Ordinal);
        });
    }

    private sealed class FaultLogger<T>(string fault, LogLevel? faultLevel = null) : ILogger<T>
    {
        public const string SensitiveMarker = "diagnostic-sink-private-endpoint";
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
            if (faultLevel is not null && faultLevel != logLevel)
                return;
            switch (fault)
            {
                case "none": return;
                case "io": throw new IOException(SensitiveMarker);
                case "cancellation": throw new OperationCanceledException(SensitiveMarker);
                case "aggregate": throw new AggregateException(new IOException(SensitiveMarker));
                default: throw new InvalidOperationException("Unknown test fault.");
            }
        }
    }

    private sealed class BoundedStepDelay(int completedSteps, Action? afterFirstStep = null)
    {
        private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public ConcurrentQueue<TimeSpan> Intervals { get; } = new();

        public Task Delay(TimeSpan interval, CancellationToken token)
        {
            Intervals.Enqueue(interval);
            var call = Interlocked.Increment(ref _calls);
            if (call == 2)
                afterFirstStep?.Invoke();
            if (call <= completedSteps)
                return Task.CompletedTask;
            _parked.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }

        public async Task WaitUntilParkedAsync(BackgroundService service)
        {
            Assert.NotNull(service.ExecuteTask);
            var completed = await Task.WhenAny(_parked.Task, service.ExecuteTask).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(completed == _parked.Task,
                "Recovery terminated before reaching its next bounded delay: " + service.ExecuteTask.Status);
            Assert.False(service.ExecuteTask.IsCompleted);
        }
    }

    private sealed class ProbeFixture : IDisposable
    {
        private readonly DeveloperReceiptAuthenticationTestFixture _files = new();
        private int _attempts;
        public DeveloperReceiptAuthenticationOptions Options { get; }
        public BoundedDeveloperReceiptAuthenticator Boundary { get; }
        public int Attempts => Volatile.Read(ref _attempts);

        public ProbeFixture(params string[] results) : this(null, results) { }
        public ProbeFixture(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<AzureKeyVaultSignResult>> sign)
            : this(sign, []) { }

        private ProbeFixture(
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<AzureKeyVaultSignResult>>? sign,
            string[] results)
        {
            var key = _files.CreateKey("probe-log-isolation");
            Options = _files.CreateAzureOptions(key, 1, 1,
                new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
            var verifier = EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(
                Options, Options.AzureSigningKeyId, new FixedTimeProvider());
            var provider = new AzureKeyVaultDeveloperReceiptAuthenticator(verifier,
                new DigestSigner((digest, token) =>
                {
                    var attempt = Interlocked.Increment(ref _attempts);
                    if (sign is not null)
                        return sign(digest, token);
                    var result = results[Math.Min(attempt - 1, results.Length - 1)];
                    if (result == "unavailable")
                        throw new DeveloperReceiptAuthenticationProviderUnavailableException();
                    using var signer = ECDsa.Create();
                    signer.ImportFromPem(key.PrivateKeyPem);
                    var signature = signer.SignHash(digest.Span, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
                    if (result == "invalid-signature")
                        signature[0] ^= 1;
                    else if (result != "valid")
                        throw new InvalidOperationException("Unknown test provider result.");
                    return ValueTask.FromResult(new AzureKeyVaultSignResult(
                        Options.AzureKeyVaultKeyUri, AzureKeyVaultRestDigestSigner.SignatureAlgorithm, signature));
                }), Options.AzureKeyVaultKeyUri, Options.AzureSigningKeyId);
            Boundary = new BoundedDeveloperReceiptAuthenticator(provider,
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), 1, TimeSpan.FromSeconds(1),
                NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance);
        }

        public DeveloperReceiptAuthenticationProviderRecoveryService CreateService(
            ILogger<DeveloperReceiptAuthenticationProviderRecoveryService> logger, BoundedStepDelay delay) =>
            new(Options, Boundary, logger, delay.Delay);

        public void Dispose()
        {
            Boundary.Dispose();
            _files.Dispose();
        }
    }

    private sealed class DigestSigner(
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
