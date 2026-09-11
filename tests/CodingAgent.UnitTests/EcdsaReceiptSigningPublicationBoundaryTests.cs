using System.Reflection;
using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Security;

namespace CodingAgent.UnitTests;

public sealed class EcdsaReceiptSigningPublicationBoundaryTests
{
    private const string Domain = "publication-boundary/v1";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static DateTimeOffset Now => DeveloperReceiptAuthenticationTestFixture.NowUtc;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task WaitingForGate_RevalidatesTrustBeforeCallingCrypto(int caseId)
    {
        var (target, revokedAt) = InvalidBoundary(caseId);
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock, revokedAt);
        var crypto = Instrument(signer);
        var subject = "owned receipt subject"u8.ToArray();

        var exception = await RunAfterGateWait(signer, clock, target, subject);

        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal(0, crypto.SignCalls);
        Assert.Equal("owned receipt subject"u8.ToArray(), subject);
        Assert.False(signer.GetRuntimeStatus().CanSign);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task WaitingForGate_ValidTrustStillSignsAndVerifies(int caseId)
    {
        var (target, revokedAt) = ValidBoundary(caseId);
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock, revokedAt);
        var crypto = Instrument(signer);
        var subject = "valid receipt subject"u8.ToArray();
        DeveloperReceiptAuthentication? authentication = null;

        var exception = await RunAfterGateWait(
            signer, clock, target, subject, receipt => authentication = receipt);

        Assert.Null(exception);
        Assert.NotNull(authentication);
        Assert.Equal(1, crypto.SignCalls);
        Assert.True(signer.Verify(Domain, authentication, subject));
        Assert.True(signer.GetRuntimeStatus().CanSign);
        AssertCleared(crypto);
        Assert.Equal("valid receipt subject"u8.ToArray(), subject);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void CryptoCompletion_RevalidatesTrustBeforePublishingReceipt(int caseId)
    {
        var (target, revokedAt) = InvalidBoundary(caseId);
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock, revokedAt);
        var crypto = Instrument(signer, () => clock.SetUtcNow(target));
        var subject = "late receipt subject"u8.ToArray();

        Assert.Throws<InvalidOperationException>(() => signer.Sign(Domain, subject));

        Assert.Equal(1, crypto.SignCalls);
        AssertCleared(crypto);
        Assert.False(signer.GetRuntimeStatus().CanSign);
        Assert.Equal("late receipt subject"u8.ToArray(), subject);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void CryptoCompletion_ValidTrustStillPublishesRealSignature(int caseId)
    {
        var (target, revokedAt) = ValidBoundary(caseId);
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock, revokedAt);
        var crypto = Instrument(signer, () => clock.SetUtcNow(target));
        var subject = "valid publication subject"u8.ToArray();

        var authentication = signer.Sign(Domain, subject);

        Assert.Equal(EcdsaDeveloperReceiptAuthenticator.AuthenticationContractId, authentication.ContractId);
        Assert.Equal(EcdsaDeveloperReceiptAuthenticator.Algorithm, authentication.Algorithm);
        Assert.Equal(1, authentication.TrustBundleSequence);
        Assert.Equal(64, Convert.FromBase64String(authentication.SignatureBase64).Length);
        Assert.True(signer.Verify(Domain, authentication, subject));
        Assert.Equal(1, crypto.SignCalls);
        AssertCleared(crypto);
        Assert.Equal("valid publication subject"u8.ToArray(), subject);
    }

    [Fact]
    public void CryptoCompletion_DisposalRejectsPublicationAndClearsReturnedSignature()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock);
        var crypto = Instrument(signer, signer.Dispose);

        Assert.Throws<ObjectDisposedException>(() => signer.Sign(Domain, "subject"u8));

        Assert.Equal(1, crypto.SignCalls);
        AssertCleared(crypto);
        Assert.False(signer.GetRuntimeStatus().CanSign);
    }

    [Fact]
    public void PublicationClock_ReentrantDisposalCannotPublishAReceipt()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock);
        var crypto = Instrument(signer, () => clock.AfterNextRead(signer.Dispose));

        Assert.Throws<ObjectDisposedException>(() => signer.Sign(Domain, "subject"u8));

        Assert.Equal(1, crypto.SignCalls);
        AssertCleared(crypto);
        Assert.False(signer.GetRuntimeStatus().CanSign);
    }

    [Fact]
    public void PublicationClock_FailureDoesNotReturnReceiptOrRetainSignature()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock);
        var crypto = Instrument(signer, () => clock.AfterNextRead(
            () => throw new InvalidOperationException("test clock unavailable")));

        Assert.Throws<InvalidOperationException>(() => signer.Sign(Domain, "subject"u8));

        Assert.Equal(1, crypto.SignCalls);
        AssertCleared(crypto);
    }

    [Fact]
    public void CryptoFailure_DoesNotPublishOrMutateCallerSubject()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock);
        var crypto = Instrument(signer);
        crypto.FailBeforeSigning = true;
        var subject = "caller owned subject"u8.ToArray();

        Assert.Throws<CryptographicException>(() => signer.Sign(Domain, subject));

        Assert.Equal(1, crypto.SignCalls);
        Assert.Null(crypto.ReturnedSignature);
        Assert.Equal("caller owned subject"u8.ToArray(), subject);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(63)]
    [InlineData(65)]
    public void InvalidProviderSignatureLength_RemainsFailClosedAndCleared(int size)
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var clock = new ControlledClock(Now);
        using var signer = CreateSigner(fixture, clock);
        var crypto = Instrument(signer);
        crypto.InvalidSignatureSize = size;

        Assert.Throws<CryptographicException>(() => signer.Sign(Domain, "subject"u8));

        Assert.Equal(1, crypto.SignCalls);
        AssertCleared(crypto);
    }

    private static async Task<Exception?> RunAfterGateWait(
        EcdsaDeveloperReceiptAuthenticator signer,
        ControlledClock clock,
        DateTimeOffset target,
        byte[] subject,
        Action<DeveloperReceiptAuthentication>? receive = null)
    {
        var gate = Field("signingGate").GetValue(signer);
        Assert.NotNull(gate);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            lock (gate)
            {
                entered.TrySetResult();
                if (!release.Wait(TestTimeout))
                    throw new TimeoutException("test gate holder did not settle");
            }
        });
        Task<DeveloperReceiptAuthentication>? signing = null;
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            clock.AfterNextRead(() => sampled.TrySetResult());
            signing = Task.Run(() => signer.Sign(Domain, subject));
            await sampled.Task.WaitAsync(TestTimeout);
            clock.SetUtcNow(target);
            release.Set();
            return await Record.ExceptionAsync(async () =>
            {
                var authentication = await signing.WaitAsync(TestTimeout);
                receive?.Invoke(authentication);
            });
        }
        finally
        {
            release.Set();
            await holder.WaitAsync(TestTimeout);
            if (signing is not null)
                _ = await Record.ExceptionAsync(async () => _ = await signing.WaitAsync(TestTimeout));
        }
    }

    private static EcdsaDeveloperReceiptAuthenticator CreateSigner(
        DeveloperReceiptAuthenticationTestFixture fixture,
        ControlledClock clock,
        DateTimeOffset? revokedAt = null)
    {
        var key = fixture.CreateKey("publication");
        var options = fixture.CreateOptions(
            key, 1, 1, new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key, revokedAt));
        return EcdsaDeveloperReceiptAuthenticator.Load(options, clock);
    }

    // Test-only instrumentation retains the actual loaded P-256 key and public trust bundle.
    // It makes lock contention and post-crypto transitions deterministic without production hooks.
    private static InstrumentedEcdsa Instrument(
        EcdsaDeveloperReceiptAuthenticator signer,
        Action? afterSigning = null)
    {
        var field = Field("signingKey");
        var inner = Assert.IsAssignableFrom<ECDsa>(field.GetValue(signer));
        var instrumented = new InstrumentedEcdsa(inner, afterSigning);
        field.SetValue(signer, instrumented);
        Assert.Same(instrumented, field.GetValue(signer));
        return instrumented;
    }

    private static FieldInfo Field(string name) => Assert.IsAssignableFrom<FieldInfo>(
        typeof(EcdsaDeveloperReceiptAuthenticator).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic));

    private static void AssertCleared(InstrumentedEcdsa crypto)
    {
        Assert.NotNull(crypto.ReturnedSignature);
        Assert.All(crypto.ReturnedSignature, value => Assert.Equal((byte)0, value));
    }

    private static (DateTimeOffset Target, DateTimeOffset? RevokedAt) InvalidBoundary(int caseId) => caseId switch
    {
        0 => (Now.AddDays(30), null),
        1 => (Now.AddDays(30).AddTicks(1), null),
        2 => (Now.AddDays(-1).AddTicks(-1), null),
        3 => (Now.AddMinutes(5), Now.AddMinutes(5)),
        4 => (Now.AddMinutes(5).AddTicks(1), Now.AddMinutes(5)),
        _ => throw new ArgumentOutOfRangeException(nameof(caseId))
    };

    private static (DateTimeOffset Target, DateTimeOffset? RevokedAt) ValidBoundary(int caseId) => caseId switch
    {
        0 => (Now, null),
        1 => (Now.AddDays(30).AddTicks(-1), null),
        2 => (Now.AddDays(-1), null),
        3 => (Now.AddMinutes(5).AddTicks(-1), Now.AddMinutes(5)),
        _ => throw new ArgumentOutOfRangeException(nameof(caseId))
    };

    private sealed class ControlledClock(DateTimeOffset initial) : TimeProvider
    {
        private readonly object sync = new();
        private DateTimeOffset utcNow = initial;
        private Action? afterNextRead;

        public override DateTimeOffset GetUtcNow()
        {
            DateTimeOffset result;
            Action? callback;
            lock (sync)
            {
                result = utcNow;
                callback = afterNextRead;
                afterNextRead = null;
            }
            callback?.Invoke();
            return result;
        }

        public void SetUtcNow(DateTimeOffset value)
        {
            lock (sync) utcNow = value;
        }

        public void AfterNextRead(Action action)
        {
            lock (sync)
            {
                Assert.Null(afterNextRead);
                afterNextRead = action;
            }
        }
    }

    private sealed class InstrumentedEcdsa(ECDsa inner, Action? afterSigning) : ECDsa
    {
        public int SignCalls { get; private set; }
        public byte[]? ReturnedSignature { get; private set; }
        public bool FailBeforeSigning { get; set; }
        public int? InvalidSignatureSize { get; set; }

        protected override byte[] SignDataCore(
            ReadOnlySpan<byte> data,
            HashAlgorithmName hashAlgorithm,
            DSASignatureFormat signatureFormat)
        {
            SignCalls++;
            if (FailBeforeSigning)
                throw new CryptographicException("test provider unavailable");
            var signature = inner.SignData(data, hashAlgorithm, signatureFormat);
            if (InvalidSignatureSize is { } size)
            {
                CryptographicOperations.ZeroMemory(signature);
                signature = Enumerable.Repeat((byte)0xA5, size).ToArray();
            }
            ReturnedSignature = signature;
            afterSigning?.Invoke();
            return signature;
        }

        public override byte[] SignHash(byte[] hash) => inner.SignHash(hash);
        public override bool VerifyHash(byte[] hash, byte[] signature) => inner.VerifyHash(hash, signature);

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
