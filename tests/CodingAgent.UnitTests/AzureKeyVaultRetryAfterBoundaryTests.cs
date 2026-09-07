using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Core;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class AzureKeyVaultRetryAfterBoundaryTests
{
    [Theory]
    [InlineData(429, false)]
    [InlineData(429, true)]
    [InlineData(503, false)]
    [InlineData(503, true)]
    [InlineData(500, false)]
    [InlineData(500, true)]
    [InlineData(408, false)]
    [InlineData(408, true)]
    public async Task ServerFloorBeyondLocalCeilingIsNotShortenedOrRetried(int status, bool httpDate)
    {
        using var fixture = new SigningFixture();
        var waits = new List<TimeSpan>();
        using var content = new TrackingContent();
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(++calls == 1
            ? Throttled(status, httpDate, content)
            : fixture.ValidResponse()));
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (delay, _) =>
        {
            Assert.True(content.Disposed);
            waits.Add(delay);
            return Task.CompletedTask;
        });

        var error = await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());

        AssertSanitized(error);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, fixture.Credential.Calls);
        Assert.Empty(waits);
        Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExhaustedRetryBudgetStillProtectsLaterCallsAndTokenAcquisition(bool httpDate)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(
            ++calls == 1 ? Throttled(429, httpDate) : fixture.ValidResponse()));
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client);

        for (var index = 0; index < 4; index++)
        {
            var error = await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
                () => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
            AssertSanitized(error);
        }
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, fixture.Credential.Calls);
    }

    [Fact]
    public async Task PermanentResponseDoesNotCreateRecoverableCooldown()
    {
        using var fixture = new SigningFixture();
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(
            ++calls == 1 ? Throttled(403, false) : fixture.ValidResponse()));
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
        var result = await signer.SignDigestAsync(new byte[32], CancellationToken.None);

        Assert.Equal(fixture.Options.AzureKeyVaultKeyUri, result.KeyId);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CallerCancellationAndInvalidDigestAreCheckedBeforeCooldown()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(Throttled(429, false)));
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => signer.SignDigestAsync(new byte[32], cancellation.Token).AsTask());
        Assert.Equal(cancellation.Token, error.CancellationToken);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => signer.SignDigestAsync(new byte[31], CancellationToken.None).AsTask());
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundedFloorPreservesDigestAndDisposesResponseBeforeWaiting(bool httpDate)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetryDelayMilliseconds = 3000;
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        var bodies = new List<string>();
        using var content = new TrackingContent();
        using var handler = new DelegateHandler(async (request, token) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(token));
            return bodies.Count == 1
                ? TimedThrottle(clock, TimeSpan.FromSeconds(2), httpDate, content)
                : fixture.ValidResponse();
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (delay, _) =>
        {
            Assert.True(content.Disposed);
            waits.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }, clock);

        await signer.SignDigestAsync(new byte[32], CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(2)], waits);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(bodies[0], bodies[1]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("past")]
    [InlineData("zero")]
    public async Task MissingOrUnusableFloorRetainsBoundedExponentialBackoff(string kind)
    {
        using var fixture = new SigningFixture();
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        using var handler = new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (kind == "invalid") response.Headers.TryAddWithoutValidation("Retry-After", "not-a-date-secret");
            if (kind == "past") response.Headers.RetryAfter = new(clock.GetUtcNow().AddDays(-1));
            if (kind == "zero") response.Headers.RetryAfter = new(TimeSpan.Zero);
            return Task.FromResult(response);
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (delay, _) =>
        {
            waits.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }, clock);

        var error = await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask());

        AssertSanitized(error);
        Assert.Equal(3, handler.Calls);
        Assert.Equal([TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)], waits);
    }

    [Fact]
    public async Task ProviderFloorNeverShortensExponentialBackoff()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureRetryDelayMilliseconds = 2000;
        fixture.Options.AzureMaxRetryDelayMilliseconds = 3000;
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(++calls == 1
            ? TimedThrottle(clock, TimeSpan.FromSeconds(1)) : fixture.ValidResponse()));
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (delay, _) =>
        {
            waits.Add(delay);
            clock.Advance(delay);
            return Task.CompletedTask;
        }, clock);

        await signer.SignDigestAsync(new byte[32], CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(2)], waits);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CooldownUsesMonotonicElapsedTimeAndExpiresDespiteWallClockJumps(bool httpDate)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var clock = new ManualClock();
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(++calls == 1
            ? TimedThrottle(clock, TimeSpan.FromMinutes(1), httpDate) : fixture.ValidResponse()));
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, timeProvider: clock);

        await Unavailable(signer);
        clock.ShiftWallClock(TimeSpan.FromDays(100));
        await Unavailable(signer);
        clock.ShiftWallClock(TimeSpan.FromDays(-200));
        await Unavailable(signer);
        Assert.Equal(1, handler.Calls);
        clock.Advance(TimeSpan.FromMinutes(1));
        await signer.SignDigestAsync(new byte[32], CancellationToken.None);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task FastClientClockCannotEraseServerRelativeDateFloor()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var clock = new ManualClock();
        using var handler = new DelegateHandler((_, _) =>
        {
            var response = TimedThrottle(clock, TimeSpan.FromMinutes(1), httpDate: true);
            clock.ShiftWallClock(TimeSpan.FromDays(1));
            return Task.FromResult(response);
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, timeProvider: clock);

        await Unavailable(signer);
        await Unavailable(signer);

        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtremeProviderFloorDoesNotOverflowOrCreateUnboundedWait(bool httpDate)
    {
        using var fixture = new SigningFixture();
        var clock = new ManualClock();
        using var handler = new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = httpDate
                ? new(DateTimeOffset.MaxValue) : new(TimeSpan.FromSeconds(int.MaxValue));
            return Task.FromResult(response);
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (_, _) => throw new InvalidOperationException("must not wait"), clock);

        await Unavailable(signer);
        await Unavailable(signer);

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task EarlyTimerWakeRechecksRemainingFloor()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetryDelayMilliseconds = 3000;
        var clock = new ManualClock();
        var waits = new List<TimeSpan>();
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(++calls == 1
            ? TimedThrottle(clock, TimeSpan.FromSeconds(2)) : fixture.ValidResponse()));
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, (delay, _) =>
        {
            waits.Add(delay);
            clock.Advance(waits.Count == 1 ? TimeSpan.FromSeconds(1) : delay);
            return Task.CompletedTask;
        }, clock);

        await signer.SignDigestAsync(new byte[32], CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)], waits);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CancellationDuringWaitPreservesCooldownAndPreventsNextRequest()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetryDelayMilliseconds = 3000;
        var clock = new ManualClock();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(++calls == 1
            ? TimedThrottle(clock, TimeSpan.FromSeconds(2)) : fixture.ValidResponse()));
        using var client = CreateClient(handler);
        var waitCount = 0;
        using var signer = fixture.CreateSigner(client, async (_, token) =>
        {
            Interlocked.Increment(ref waitCount);
            waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, clock);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var operation = signer.SignDigestAsync(new byte[32], cancellation.Token).AsTask();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, handler.Calls);

        using var anotherCancellation = new CancellationTokenSource();
        var another = signer.SignDigestAsync(new byte[32], anotherCancellation.Token).AsTask();
        Assert.Equal(2, waitCount);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, fixture.Credential.Calls);
        anotherCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => another);

        clock.Advance(TimeSpan.FromSeconds(2));
        await signer.SignDigestAsync(new byte[32], CancellationToken.None);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentResponsesCanExtendButNeverShortenAnOutstandingFloor(bool longResponseFirst)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var clock = new ManualClock();
        var firstResponse = NewResponseSource();
        var secondResponse = NewResponseSource();
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => ++calls switch
        {
            1 => firstResponse.Task,
            2 => secondResponse.Task,
            _ => Task.FromResult(fixture.ValidResponse())
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, timeProvider: clock);
        var first = signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask();
        var second = signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask();
        Assert.Equal(2, handler.Calls);
        firstResponse.SetResult(TimedThrottle(clock, TimeSpan.FromSeconds(longResponseFirst ? 10 : 1)));
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => first);
        secondResponse.SetResult(TimedThrottle(clock, TimeSpan.FromSeconds(longResponseFirst ? 1 : 10)));
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => second);
        clock.Advance(TimeSpan.FromSeconds(9));
        await Unavailable(signer);
        Assert.Equal(2, handler.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        await signer.SignDigestAsync(new byte[32], CancellationToken.None);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task InFlightSuccessDoesNotEraseAnotherRequestsCooldown()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var clock = new ManualClock();
        var firstResponse = NewResponseSource();
        var secondResponse = NewResponseSource();
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => ++calls == 1 ? firstResponse.Task : secondResponse.Task);
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, timeProvider: clock);
        var first = signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask();
        var second = signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask();
        firstResponse.SetResult(TimedThrottle(clock, TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => first);
        secondResponse.SetResult(fixture.ValidResponse());
        await second;

        await Unavailable(signer);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CooldownLearnedDuringTokenAcquisitionIsCheckedAgainBeforeSend()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var clock = new ManualClock();
        var response = NewResponseSource();
        var releaseToken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Credential.BeforeReturn = (call, _) => call == 2 ? releaseToken.Task : Task.CompletedTask;
        using var handler = new DelegateHandler((_, _) => response.Task);
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, timeProvider: clock);
        var first = signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask();
        var second = signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask();
        Assert.Equal(2, fixture.Credential.Calls);
        Assert.Equal(1, handler.Calls);
        response.SetResult(TimedThrottle(clock, TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => first);
        releaseToken.SetResult();
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => second);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ConcurrentExtensionCannotCreateAnUnboundedWaitLoop()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetryDelayMilliseconds = 3000;
        var clock = new ManualClock();
        var firstResponse = NewResponseSource();
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => ++calls == 1 ? firstResponse.Task :
            Task.FromResult(TimedThrottle(clock, TimeSpan.FromSeconds(2))));
        using var client = CreateClient(handler);
        Task<AzureKeyVaultSignResult>? first = null;
        var waits = new List<TimeSpan>();
        using var signer = fixture.CreateSigner(client, async (delay, _) =>
        {
            waits.Add(delay);
            clock.Advance(TimeSpan.FromSeconds(1));
            firstResponse.SetResult(TimedThrottle(clock, TimeSpan.FromSeconds(4)));
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => first!);
        }, clock);
        first = signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask();
        await Unavailable(signer);
        await Unavailable(signer);

        Assert.Equal([TimeSpan.FromSeconds(2)], waits);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CooldownIsPerSignerNotProcessGlobal()
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var clock = new ManualClock();
        using var throttledHandler = new DelegateHandler((_, _) => Task.FromResult(TimedThrottle(clock, TimeSpan.FromMinutes(1))));
        using var healthyHandler = new DelegateHandler((_, _) => Task.FromResult(fixture.ValidResponse()));
        using var throttledClient = CreateClient(throttledHandler);
        using var healthyClient = CreateClient(healthyHandler);
        using var throttledSigner = fixture.CreateSigner(throttledClient, timeProvider: clock);
        using var healthySigner = fixture.CreateSigner(healthyClient, timeProvider: clock);

        await Unavailable(throttledSigner);
        await healthySigner.SignDigestAsync(new byte[32], CancellationToken.None);
        await Unavailable(throttledSigner);
        Assert.Equal(1, throttledHandler.Calls);
        Assert.Equal(1, healthyHandler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualAuthenticatorRecoversOnlyAfterCooldownAndVerifiedSignature(bool invalidSignature)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetries = 0;
        var clock = new ManualClock();
        var calls = 0;
        using var handler = new DelegateHandler(async (request, token) =>
        {
            if (++calls == 1) return TimedThrottle(clock, TimeSpan.FromMinutes(1));
            var digest = ReadDigest(await request.Content!.ReadAsStringAsync(token));
            return fixture.ValidResponse(invalidSignature ? new byte[32] : digest);
        });
        using var client = CreateClient(handler);
        using var signer = fixture.CreateSigner(client, timeProvider: clock);
        using var authenticator = fixture.CreateAuthenticator(signer);
        var subject = Encoding.UTF8.GetBytes("receipt cooldown recovery boundary");
        for (var index = 0; index < 2; index++)
        {
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
                () => authenticator.SignAsync("developer-command/v3", subject, CancellationToken.None).AsTask());
            Assert.False(authenticator.CanSign);
            Assert.True(authenticator.RequiresRecoveryProbe);
        }
        Assert.Equal(1, handler.Calls);
        clock.Advance(TimeSpan.FromMinutes(1));
        if (invalidSignature)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => authenticator.SignAsync("developer-command/v3", subject, CancellationToken.None).AsTask());
            Assert.False(authenticator.CanSign);
            Assert.False(authenticator.RequiresRecoveryProbe);
        }
        else
        {
            var signed = await authenticator.SignAsync("developer-command/v3", subject, CancellationToken.None);
            Assert.True(authenticator.Verify("developer-command/v3", signed, subject));
            Assert.True(authenticator.CanSign);
            Assert.False(authenticator.RequiresRecoveryProbe);
        }
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealLoopbackTransportDoesNotSendBeforeProviderFloor(bool httpDate)
    {
        using var fixture = new SigningFixture();
        fixture.Options.AzureMaxRetryDelayMilliseconds = 3000;
        await using var peer = new ThrottlingPeer(fixture, httpDate);
        using var sockets = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        using var rewrite = new LoopbackRewriteHandler(fixture.Options, peer.Endpoint, sockets);
        using var client = CreateClient(rewrite);
        using var signer = fixture.CreateSigner(client);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await signer.SignDigestAsync(new byte[32], cancellation.Token);
        await peer.Completion.WaitAsync(cancellation.Token);

        Assert.Equal(2, peer.Bodies.Count);
        Assert.Equal(peer.Bodies[0], peer.Bodies[1]);
        Assert.True(peer.ObservedDelay >= TimeSpan.FromSeconds(1), $"Observed provider retry delay: {peer.ObservedDelay}");
    }

    private static async Task Unavailable(AzureKeyVaultRestDigestSigner signer) =>
        AssertSanitized(await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => signer.SignDigestAsync(new byte[32], CancellationToken.None).AsTask()));

    private static TaskCompletionSource<HttpResponseMessage> NewResponseSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage TimedThrottle(ManualClock clock, TimeSpan duration,
        bool httpDate = false, HttpContent? content = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = content };
        response.Headers.Date = clock.GetUtcNow();
        response.Headers.RetryAfter = httpDate
            ? new(clock.GetUtcNow() + duration) : new(duration);
        return response;
    }

    private static byte[] ReadDigest(string body)
    {
        using var json = JsonDocument.Parse(body);
        Assert.Equal("ES256", json.RootElement.GetProperty("alg").GetString());
        var value = json.RootElement.GetProperty("value").GetString()!;
        return Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=");
    }

    private static HttpResponseMessage Throttled(int status, bool httpDate, HttpContent? content = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        response.Headers.RetryAfter = httpDate
            ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(1))
            : new RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
        return response;
    }

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler)
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private static void AssertSanitized(Exception error)
    {
        Assert.Equal(DeveloperReceiptAuthenticationProviderUnavailableException.PublicMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("vault.azure.net", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SigningFixture : IDisposable
    {
        private readonly DeveloperReceiptAuthenticationTestFixture _fixture = new();
        private readonly ECDsa _key;
        public DeveloperReceiptAuthenticationOptions Options { get; }
        public RecordingCredential Credential { get; } = new();

        public SigningFixture()
        {
            var key = _fixture.CreateKey("retry-after-boundary");
            _key = ECDsa.Create();
            _key.ImportFromPem(key.PrivateKeyPem);
            Options = _fixture.CreateAzureOptions(key, 1, 1,
                new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
            Options.AzureMaxRetries = 2;
            Options.AzureRetryDelayMilliseconds = 50;
            Options.AzureMaxRetryDelayMilliseconds = 200;
        }

        public AzureKeyVaultRestDigestSigner CreateSigner(HttpClient client,
            Func<TimeSpan, CancellationToken, Task>? delay = null, TimeProvider? timeProvider = null) =>
            new(Options, Credential, client, delay: delay, timeProvider: timeProvider);

        public AzureKeyVaultDeveloperReceiptAuthenticator CreateAuthenticator(IAzureKeyVaultDigestSigner signer) =>
            new(EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(Options, Options.AzureSigningKeyId,
                new TrustClock()), signer, Options.AzureKeyVaultKeyUri, Options.AzureSigningKeyId);

        public HttpResponseMessage ValidResponse(byte[]? digest = null) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                kid = Options.AzureKeyVaultKeyUri,
                value = Convert.ToBase64String(_key.SignHash(digest ?? new byte[32],
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_')
            }), Encoding.UTF8, "application/json")
        };

        public void Dispose()
        {
            _key.Dispose();
            _fixture.Dispose();
        }
    }

    private sealed class RecordingCredential : TokenCredential
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public override AccessToken GetToken(TokenRequestContext requestContext,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Func<int, CancellationToken, Task>? BeforeReturn { get; set; }
        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var call = Interlocked.Increment(ref _calls);
            if (BeforeReturn is { } beforeReturn) await beforeReturn(call, cancellationToken);
            return new AccessToken("secret-token", DateTimeOffset.UtcNow.AddMinutes(5));
        }
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return send(request, cancellationToken);
        }
    }

    private sealed class TrackingContent : ByteArrayContent
    {
        public TrackingContent() : base([]) { }
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }
    private sealed class TrustClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DeveloperReceiptAuthenticationTestFixture.NowUtc;
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private long _wallTicks = new DateTimeOffset(2026, 9, 6, 0, 0, 0, TimeSpan.Zero).Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _wallTicks), TimeSpan.Zero);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
        public void ShiftWallClock(TimeSpan delta) => Interlocked.Add(ref _wallTicks, delta.Ticks);
    }

    // Test-only loopback rewrite; production HTTPS, egress proxy, and trust remain unchanged.
    private sealed class LoopbackRewriteHandler(DeveloperReceiptAuthenticationOptions options,
        Uri endpoint, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal($"{options.AzureKeyVaultKeyUri}/sign?api-version={AzureKeyVaultRestDigestSigner.ApiVersion}", request.RequestUri!.AbsoluteUri);
            Assert.Equal("secret-token", request.Headers.Authorization!.Parameter);
            request.RequestUri = endpoint;
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            return base.SendAsync(request, token);
        }
    }

    private sealed class ThrottlingPeer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(15));
        public List<string> Bodies { get; } = [];
        public TimeSpan ObservedDelay { get; private set; }
        public Uri Endpoint { get; }
        public Task Completion { get; }
        public ThrottlingPeer(SigningFixture fixture, bool httpDate)
        {
            _listener.Start();
            Endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/sign");
            Completion = ServeAsync(fixture, httpDate);
        }
        private async Task ServeAsync(SigningFixture fixture, bool httpDate)
        {
            using var first = await _listener.AcceptTcpClientAsync(_stop.Token);
            var stream = first.GetStream();
            Bodies.Add(await ReadRequestAsync(stream, _stop.Token));
            var now = DateTimeOffset.UtcNow;
            var retryAfter = httpDate ? now.AddSeconds(1).ToString("R") : "1";
            var sent = Stopwatch.GetTimestamp();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 429 Too Many Requests\r\nDate: {now:R}\r\nRetry-After: {retryAfter}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _stop.Token);
            await stream.FlushAsync(_stop.Token);
            first.Dispose();
            using var second = await _listener.AcceptTcpClientAsync(_stop.Token);
            var next = second.GetStream();
            Bodies.Add(await ReadRequestAsync(next, _stop.Token));
            ObservedDelay = Stopwatch.GetElapsedTime(sent);
            using var response = fixture.ValidResponse(ReadDigest(Bodies[^1]));
            var bytes = await response.Content.ReadAsByteArrayAsync(_stop.Token);
            await next.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), _stop.Token);
            await next.WriteAsync(bytes, _stop.Token);
        }
        private static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken token)
        {
            using var header = new MemoryStream();
            var one = new byte[1];
            while (true)
            {
                Assert.Equal(1, await stream.ReadAsync(one, token));
                header.WriteByte(one[0]);
                Assert.True(header.Length <= 4096);
                var bytes = header.GetBuffer();
                var n = (int)header.Length;
                if (n >= 4 && bytes[n - 4] == 13 && bytes[n - 3] == 10 && bytes[n - 2] == 13 && bytes[n - 1] == 10) break;
            }
            var lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n");
            var length = int.Parse(Assert.Single(lines, line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1]);
            Assert.InRange(length, 1, 4096);
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, token);
            return Encoding.UTF8.GetString(body);
        }
        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try { await Completion; }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            _stop.Dispose();
        }
    }

}
