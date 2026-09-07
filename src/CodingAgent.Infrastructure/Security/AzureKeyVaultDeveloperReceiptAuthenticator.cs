using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;

namespace CodingAgent.Infrastructure.Security;

/// <summary>
/// External ES256 signer that publishes a receipt only after the provider result is key-bound and
/// independently verified with the digest-pinned local trust bundle.
/// </summary>
internal sealed class AzureKeyVaultDeveloperReceiptAuthenticator :
    IDeveloperReceiptAuthenticator,
    IDisposable
{
    private readonly EcdsaDeveloperReceiptAuthenticator _verifier;
    private readonly IAzureKeyVaultDigestSigner _digestSigner;
    private readonly string _configuredKeyUri;
    private readonly string _signingKeyId;
    private readonly object _providerStateSync = new();
    private ProviderState _providerState;
    private object _failureGeneration = new();
    private int _disposed;

    public static AzureKeyVaultDeveloperReceiptAuthenticator Load(
        DeveloperReceiptAuthenticationOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        EcdsaDeveloperReceiptAuthenticator? verifier = null;
        AzureKeyVaultRestDigestSigner? digestSigner = null;
        try
        {
            verifier = EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(
                options,
                options.AzureSigningKeyId,
                timeProvider);
            digestSigner = AzureKeyVaultRestDigestSigner.Create(options);
            var result = new AzureKeyVaultDeveloperReceiptAuthenticator(
                verifier,
                digestSigner,
                options.AzureKeyVaultKeyUri,
                options.AzureSigningKeyId);
            verifier = null;
            digestSigner = null;
            return result;
        }
        finally
        {
            verifier?.Dispose();
            digestSigner?.Dispose();
        }
    }

    internal AzureKeyVaultDeveloperReceiptAuthenticator(
        EcdsaDeveloperReceiptAuthenticator verifier,
        IAzureKeyVaultDigestSigner digestSigner,
        string configuredKeyUri,
        string signingKeyId)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(digestSigner);
        if (!AzureKeyVaultKeyUriPolicy.IsCanonicalVersionedKeyUri(configuredKeyUri) ||
            !DeveloperReceiptAuthenticationOptions.IsLowercaseSha256(signingKeyId))
        {
            throw new InvalidOperationException(
                "Azure Key Vault receipt signing configuration is incomplete.");
        }

        _verifier = verifier;
        _digestSigner = digestSigner;
        _configuredKeyUri = configuredKeyUri;
        _signingKeyId = signingKeyId;
    }

    public bool CanSign => GetRuntimeStatus().CanSign;

    internal bool RequiresRecoveryProbe
    {
        get
        {
            lock (_providerStateSync)
                return _disposed == 0 && _providerState is ProviderState.Unavailable;
        }
    }

    public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return new(DeveloperReceiptAuthenticationRuntimeCondition.Unavailable);

        var trustStatus = _verifier.GetRuntimeStatus();
        if (trustStatus.Condition is not DeveloperReceiptAuthenticationRuntimeCondition.Ready)
            return trustStatus;
        lock (_providerStateSync)
        {
            return _disposed == 0 && _providerState is ProviderState.Available
                ? trustStatus
                : trustStatus with
                {
                    Condition = DeveloperReceiptAuthenticationRuntimeCondition.Unavailable
                };
        }
    }

    public DeveloperReceiptAuthentication Sign(
        string receiptDomain,
        ReadOnlySpan<byte> receiptSubject) =>
        SignAsync(receiptDomain, receiptSubject.ToArray(), CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

    public async ValueTask<DeveloperReceiptAuthentication> SignAsync(
        string receiptDomain,
        ReadOnlyMemory<byte> receiptSubject,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        EcdsaDeveloperReceiptAuthenticator.ValidateReceiptInput(
            receiptDomain,
            receiptSubject.Span);
        var trustStatus = _verifier.GetRuntimeStatus();
        if (trustStatus.Condition is not DeveloperReceiptAuthenticationRuntimeCondition.Ready)
            throw new InvalidOperationException(
                "Developer receipt trust material is not ready for external signing.");

        var failureGeneration = BeginSignAttempt();
        var authentication = new DeveloperReceiptAuthentication(
            EcdsaDeveloperReceiptAuthenticator.AuthenticationContractId,
            EcdsaDeveloperReceiptAuthenticator.Algorithm,
            _signingKeyId,
            _verifier.TrustBundleSequence,
            string.Empty);
        var signatureInput = EcdsaDeveloperReceiptAuthenticator.CreateSignatureInput(
            receiptDomain,
            authentication,
            receiptSubject.Span);
        var digest = SHA256.HashData(signatureInput);
        AzureKeyVaultSignResult? result = null;
        try
        {
            try
            {
                result = await _digestSigner.SignDigestAsync(
                    digest,
                    cancellationToken).ConfigureAwait(false);
                // A non-cooperative provider must not publish a cancelled result or reopen admission.
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (DeveloperReceiptAuthenticationProviderUnavailableException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MarkProviderUnavailable(recoveryProbeRequired: true);
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                MarkProviderUnavailable(recoveryProbeRequired: false);
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException(
                    "Azure Key Vault receipt signing failed a permanent provider boundary.");
            }

            if (result is null || !string.Equals(
                    result.Algorithm,
                    AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                    StringComparison.Ordinal) ||
                !string.Equals(result.KeyId, _configuredKeyUri, StringComparison.Ordinal) ||
                result.Signature is not { Length: AzureKeyVaultRestDigestSigner.SignatureBytes })
            {
                MarkProviderUnavailable(recoveryProbeRequired: false);
                throw new InvalidOperationException(
                    "Azure Key Vault receipt signing result failed canonical validation.");
            }

            var signed = authentication with
            {
                SignatureBase64 = Convert.ToBase64String(result.Signature)
            };
            if (!_verifier.Verify(receiptDomain, signed, receiptSubject.Span))
            {
                MarkProviderUnavailable(recoveryProbeRequired: false);
                throw new InvalidOperationException(
                    "Azure Key Vault receipt signature failed local trust-bundle verification.");
            }

            CompleteSignAttempt(failureGeneration, cancellationToken);
            return signed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            MarkProviderUnavailable(recoveryProbeRequired: true);
            throw;
        }
        finally
        {
            if (result?.Signature is { } signature)
                CryptographicOperations.ZeroMemory(signature);
            CryptographicOperations.ZeroMemory(digest);
            CryptographicOperations.ZeroMemory(signatureInput);
        }
    }

    public bool Verify(
        string receiptDomain,
        DeveloperReceiptAuthentication authentication,
        ReadOnlySpan<byte> receiptSubject)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        return _verifier.Verify(receiptDomain, authentication, receiptSubject);
    }

    public void Dispose()
    {
        lock (_providerStateSync)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
        }
        if (_digestSigner is IDisposable disposable)
            disposable.Dispose();
        _verifier.Dispose();
    }

    private object BeginSignAttempt()
    {
        lock (_providerStateSync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            ThrowIfPermanentlyUnavailable();
            return _failureGeneration;
        }
    }

    private void CompleteSignAttempt(object failureGeneration, CancellationToken cancellationToken)
    {
        bool transitioned;
        lock (_providerStateSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            ThrowIfPermanentlyUnavailable();
            // A valid signature from before any observed failure is not evidence of recovery.
            // Keep the same generation on success so concurrent healthy calls remain admissible.
            if (!ReferenceEquals(failureGeneration, _failureGeneration))
                throw new DeveloperReceiptAuthenticationProviderUnavailableException();
            transitioned = _providerState is not ProviderState.Available;
            _providerState = ProviderState.Available;
        }
        if (transitioned)
            RecordAvailabilityTransition("available");
    }

    private void MarkProviderUnavailable(bool recoveryProbeRequired)
    {
        bool transitioned;
        lock (_providerStateSync)
        {
            // Permanent provider/identity/crypto faults require operator repair and a new instance.
            // Late cancellations, transient failures and successes cannot downgrade that latch.
            if (_disposed != 0 || _providerState is ProviderState.PermanentlyUnavailable)
                return;
            transitioned = _providerState is ProviderState.Available;
            _providerState = recoveryProbeRequired
                ? ProviderState.Unavailable
                : ProviderState.PermanentlyUnavailable;
            _failureGeneration = new object();
        }
        if (transitioned)
            RecordAvailabilityTransition("unavailable");
    }

    // Caller holds _providerStateSync. Never expose provider identifiers or retained exceptions.
    private void ThrowIfPermanentlyUnavailable()
    {
        if (_providerState is ProviderState.PermanentlyUnavailable)
            throw new InvalidOperationException(
                "Azure Key Vault receipt signing is permanently unavailable for this instance.");
    }

    private enum ProviderState
    {
        Unavailable,
        Available,
        PermanentlyUnavailable
    }

    private static void RecordAvailabilityTransition(string state)
    {
        try
        {
            AgentDiagnostics.DeveloperReceiptSigningProviderAvailabilityTransitions.Add(
                1,
                new KeyValuePair<string, object?>("state", state));
        }
        catch
        {
            // Metrics must never alter signing semantics.
        }
    }
}
