using System.Reflection;
using System.Text;
using CodingAgent.Api.Security;
using CodingAgent.Application.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.IntegrationTests;

public sealed class SourceBindingKeyRetirementTests
{
    private const string Header = "X-Agent-Source-Binding-Signature";
    private const string Path = "/workspace/re\u0301po-42";
    private const string Identity = "  tenant-a/re\u0301po-42  ";
    private const string RetiredError = "The source identity binding verifier is no longer available.";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderDisposal_ZeroesEveryOwnedKeyArray(bool asynchronous)
    {
        using var provider = Provider();
        var verifier = provider.GetRequiredService<SourceIdentityBindingVerifier>();
        var arrays = OwnedKeys(verifier);
        Assert.Equal(Keys().Select(Encoding.UTF8.GetBytes), arrays);
        Assert.All(arrays, bytes => Assert.Contains(bytes, value => value != 0));

        await Retire(provider, asynchronous);

        Assert.All(arrays, bytes => Assert.All(bytes, value => Assert.Equal((byte)0, value)));
        Assert.Same(arrays, OwnedKeys(verifier));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task ProviderDisposal_RetainedReferenceRejectsPreviouslyValidSignatures(bool asynchronous, int key)
    {
        using var provider = Provider();
        var verifier = provider.GetRequiredService<SourceIdentityBindingVerifier>();
        var request = SignedRequest(Signature(key));
        Assert.True(verifier.TryValidate(request, Path, Identity, out var before));
        Assert.Null(before);

        await Retire(provider, asynchronous);

        AssertRetired(verifier, request);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DevelopmentBypass_IsRetiredEvenWithoutConfiguredKeys(bool configuredKeys)
    {
        using var provider = Provider(required: false, configuredKeys: configuredKeys);
        var verifier = provider.GetRequiredService<SourceIdentityBindingVerifier>();
        Assert.True(verifier.TryValidate(null!, null!, null, out var before));
        Assert.Null(before);

        provider.Dispose();

        AssertRetired(verifier, null!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiredVerifier_DoesNotReadExternalRequestHeaders(bool required)
    {
        using var provider = Provider(required: required);
        var verifier = provider.GetRequiredService<SourceIdentityBindingVerifier>();
        using var feature = new ObservedRequestFeature("not-a-signature", hold: false, throwOnRead: true);
        var request = Request(feature);
        provider.Dispose();
        var accepted = true;
        string? error = null;

        var exception = Record.Exception(() => accepted = verifier.TryValidate(request, null!, null, out error));

        Assert.Null(exception);
        Assert.Equal(0, feature.ReadCount);
        Assert.False(accepted);
        Assert.Equal(RetiredError, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiringOneProvider_DoesNotEraseAnotherInstancesAuthority(bool asynchronous)
    {
        var options = Options();
        using var first = Provider(options);
        using var second = Provider(options);
        var retiring = first.GetRequiredService<SourceIdentityBindingVerifier>();
        var alive = second.GetRequiredService<SourceIdentityBindingVerifier>();
        var survivingKeys = OwnedKeys(alive);
        for (var i = 0; i < survivingKeys.Length; i++)
            Assert.NotSame(OwnedKeys(retiring)[i], survivingKeys[i]);

        await Retire(first, asynchronous);

        foreach (var key in Enumerable.Range(0, Keys().Length))
        {
            Assert.True(alive.TryValidate(SignedRequest(Signature(key)), Path, Identity, out var error));
            Assert.Null(error);
            Assert.Equal(Encoding.UTF8.GetBytes(Keys()[key]), survivingKeys[key]);
        }
        AssertRetired(retiring, SignedRequest(Signature(0)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearedKeyBytes_NeverBecomeNewAuthorizationMaterial(bool asynchronous)
    {
        using var provider = Provider();
        var verifier = provider.GetRequiredService<SourceIdentityBindingVerifier>();
        var request = SignedRequest(ZeroKeySignature());
        Assert.False(verifier.TryValidate(request, Path, Identity, out _));

        await Retire(provider, asynchronous);

        AssertRetired(verifier, request);
    }

    [Fact]
    public async Task RepeatedConcurrentDisposal_IsIdempotentAndLeavesOnlyRetiredReferences()
    {
        using var provider = Provider();
        var verifier = provider.GetRequiredService<SourceIdentityBindingVerifier>();
        var arrays = OwnedKeys(verifier);
        // The optional cast lets the exact test compile against the original non-disposable type.
        // Original behavior is rejected by owned-byte and authorization assertions below.
        var disposable = (object)verifier as IDisposable;
        using var start = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            Assert.True(start.Wait(Limit));
            var request = SignedRequest(worker % 2 == 0 ? Signature(0) : ZeroKeySignature());
            for (var i = 0; i < 64; i++)
            {
                if (worker < 4) disposable?.Dispose();
                else verifier.TryValidate(request, Path, Identity, out _);
            }
        })).ToArray();
        start.Set();
        await Task.WhenAll(tasks).WaitAsync(Limit);
        provider.Dispose();
        disposable?.Dispose();

        Assert.All(arrays, bytes => Assert.All(bytes, value => Assert.Equal((byte)0, value)));
        AssertRetired(verifier, SignedRequest(Signature(0)));
        AssertRetired(verifier, SignedRequest(ZeroKeySignature()));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, -1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, -1)]
    public async Task HeldHeaderRead_DoesNotDelayRetirementOrResumeAuthorization(bool asynchronous, int key)
    {
        using var provider = Provider();
        var verifier = provider.GetRequiredService<SourceIdentityBindingVerifier>();
        var arrays = OwnedKeys(verifier);
        using var feature = new ObservedRequestFeature(key < 0 ? ZeroKeySignature() : Signature(key), hold: true);
        var request = Request(feature);
        Assert.Equal(0, feature.ReadCount);
        var validation = Task.Factory.StartNew(() =>
        {
            var accepted = verifier.TryValidate(request, Path, Identity, out var error);
            return (Accepted: accepted, Error: error);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? disposal = null;
        var clearedWhileHeld = false;
        var disposedWhileHeld = false;
        try
        {
            Assert.True(feature.Entered.Wait(Limit));
            disposal = Task.Run(async () => await Retire(provider, asynchronous));
            await disposal.WaitAsync(Limit);
            disposedWhileHeld = !feature.Release.IsSet && !validation.IsCompleted;
            clearedWhileHeld = arrays.All(bytes => bytes.All(value => value == 0));
        }
        finally
        {
            feature.Release.Set();
            await validation.WaitAsync(Limit);
            if (disposal is not null) await disposal.WaitAsync(Limit);
        }
        var result = await validation;

        Assert.True(disposedWhileHeld && clearedWhileHeld && !result.Accepted && result.Error == RetiredError,
            $"Disposed while held={disposedWhileHeld}; cleared while held={clearedWhileHeld}; " +
            $"accepted after retirement={result.Accepted}; error={result.Error}");
    }

    [Theory]
    [InlineData(0, "v1=b14478f6a76e6347f3e2a642b063dd7e0357c099baf127a6bf69851f90cd7895")]
    [InlineData(1, "v1=9f8e43136c316c86c9bcbbf874990c00ff84a319438ee21a81e51cbbc01c11a5")]
    [InlineData(2, "v1=04a9838eba08356c5baf36138cf1854e46e4edc28f8dab98f73a9d463b494f8f")]
    public void LiveVerifier_PreservesIndependentUnicodeLengthFramedSignatureVectors(int key, string expected)
    {
        // Fixed vectors were generated independently using Python hmac/hashlib and NFC UTF-8 framing.
        using var provider = Provider();
        var verifier = provider.GetRequiredService<SourceIdentityBindingVerifier>();
        Assert.Equal(expected, Signature(key));
        var request = SignedRequest("v1=" + expected[3..].ToUpperInvariant());

        Assert.True(verifier.TryValidate(request, Path.Normalize(NormalizationForm.FormC),
            Identity.Trim().Normalize(NormalizationForm.FormC), out var error));
        Assert.Null(error);
        Assert.False(verifier.TryValidate(request, Path + "-other", Identity, out _));
        Assert.False(verifier.TryValidate(request, Path, Identity.Trim() + "-other", out _));
    }

    private static string[] Keys() => [new string('n', 32), new string('o', 80), new string('k', 28) + "\U0001F600"];

    private static SourceMutationLockOptions Options(bool required = true, bool configuredKeys = true) => new()
    {
        IdentityMode = SourceMutationLockIdentityMode.Explicit,
        RequireSignedBindings = required,
        BindingSignatureHeaderName = Header,
        BindingSigningKeys = configuredKeys ? Keys().ToList() : []
    };

    private static ServiceProvider Provider(bool required = true, bool configuredKeys = true) => Provider(Options(required, configuredKeys));

    private static ServiceProvider Provider(SourceMutationLockOptions options)
    {
        var services = new ServiceCollection();
        services.AddSingleton(options);
        // Match Program.cs: the DI container constructs and therefore owns this singleton.
        services.AddSingleton<SourceIdentityBindingVerifier>();
        return services.BuildServiceProvider();
    }

    private static async ValueTask Retire(ServiceProvider provider, bool asynchronous)
    {
        if (asynchronous) await provider.DisposeAsync();
        else provider.Dispose();
    }

    private static byte[][] OwnedKeys(SourceIdentityBindingVerifier verifier) =>
        Assert.IsType<byte[][]>(typeof(SourceIdentityBindingVerifier)
            .GetField("_signingKeys", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(verifier));

    private static string Signature(int key) => SourceIdentityBindingVerifier.CreateSignature(Keys()[key], Path, Identity);

    private static string ZeroKeySignature() => SourceIdentityBindingVerifier.CreateSignature(new string('\0', 32), Path, Identity);

    private static HttpRequest SignedRequest(string signature)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[Header] = signature;
        return context.Request;
    }

    private static HttpRequest Request(IHttpRequestFeature feature)
    {
        var features = new FeatureCollection();
        features.Set(feature);
        return new DefaultHttpContext(features).Request;
    }

    private static void AssertRetired(SourceIdentityBindingVerifier verifier, HttpRequest request)
    {
        Assert.False(verifier.TryValidate(request, Path, Identity, out var error));
        Assert.Equal(RetiredError, error);
    }

    private sealed class ObservedRequestFeature(string signature, bool hold, bool throwOnRead = false) : IHttpRequestFeature, IDisposable
    {
        private IHeaderDictionary _headers = new HeaderDictionary { [Header] = signature };
        private int _readCount;
        public int ReadCount => Volatile.Read(ref _readCount);
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public IHeaderDictionary Headers
        {
            get
            {
                Interlocked.Increment(ref _readCount);
                if (throwOnRead) throw new InvalidOperationException("Retired verifier accessed external request headers.");
                if (hold)
                {
                    Entered.Set();
                    if (!Release.Wait(Limit + Limit)) throw new TimeoutException("Header fixture was not released.");
                }
                return _headers;
            }
            set => _headers = value;
        }
        public string Protocol { get; set; } = "HTTP/1.1";
        public string Scheme { get; set; } = "http";
        public string Method { get; set; } = "POST";
        public string PathBase { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string QueryString { get; set; } = string.Empty;
        public string RawTarget { get; set; } = string.Empty;
        public Stream Body { get; set; } = Stream.Null;
        public void Dispose()
        {
            Release.Dispose();
            Entered.Dispose();
        }
    }
}
