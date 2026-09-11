using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

namespace CodingAgent.Infrastructure.Security;

/// <summary>
/// Worker-only ECDSA P-256 signer and public-key verifier for durable Developer receipts. The
/// private key is loaded from a stable regular file and is never serialized into a receipt, journal,
/// prompt, log, or exception. Historical public keys may remain in the pinned trust bundle for
/// verification-only rotation; an explicitly revoked key always fails closed.
/// </summary>
public sealed class EcdsaDeveloperReceiptAuthenticator : IDeveloperReceiptAuthenticator, IDisposable
{
    public const string AuthenticationContractId = "developer-receipt-authentication/v1";
    public const string Algorithm = "ecdsa-p256-sha256-p1363";
    public const string TrustBundleSchemaVersion = "coding-agent-developer-receipt-trust-bundle/v1";
    public const int MaximumSigningKeyBytes = 32 * 1024;
    public const int MaximumTrustBundleBytes = 256 * 1024;
    public const int MaximumTrustedKeys = 32;

    private const string P256Oid = "1.2.840.10045.3.1.7";
    private static ReadOnlySpan<byte> AuthenticationDomain =>
        "CODING-AGENT-DEVELOPER-RECEIPT-AUTHENTICATION-V1"u8;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };

    private readonly object signingGate = new();
    private readonly ECDsa? signingKey;
    private readonly string signingKeyId;
    private readonly IReadOnlyDictionary<string, TrustedPublicKey> trustedKeys;
    private readonly long trustBundleSequence;
    private readonly DateTimeOffset trustBundleValidFromUtc;
    private readonly DateTimeOffset trustBundleValidUntilUtc;
    private readonly TimeProvider timeProvider;
    private bool disposed;

    private EcdsaDeveloperReceiptAuthenticator(
        ECDsa? signingKey,
        string signingKeyId,
        IReadOnlyDictionary<string, TrustedPublicKey> trustedKeys,
        long trustBundleSequence,
        DateTimeOffset trustBundleValidFromUtc,
        DateTimeOffset trustBundleValidUntilUtc,
        TimeProvider timeProvider)
    {
        this.signingKey = signingKey;
        this.signingKeyId = signingKeyId;
        this.trustedKeys = trustedKeys;
        this.trustBundleSequence = trustBundleSequence;
        this.trustBundleValidFromUtc = trustBundleValidFromUtc;
        this.trustBundleValidUntilUtc = trustBundleValidUntilUtc;
        this.timeProvider = timeProvider;
    }

    public bool CanSign => GetRuntimeStatus().CanSign;

    public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus()
    {
        lock (signingGate)
        {
            if (disposed)
                return new(DeveloperReceiptAuthenticationRuntimeCondition.Unavailable);

            var nowUtc = timeProvider.GetUtcNow();
            if (nowUtc < trustBundleValidFromUtc)
            {
                return new(
                    DeveloperReceiptAuthenticationRuntimeCondition.TrustBundleNotYetValid,
                    trustBundleSequence,
                    trustBundleValidUntilUtc);
            }
            if (nowUtc >= trustBundleValidUntilUtc)
            {
                return new(
                    DeveloperReceiptAuthenticationRuntimeCondition.TrustBundleExpired,
                    trustBundleSequence,
                    trustBundleValidUntilUtc);
            }
            if (!trustedKeys.TryGetValue(signingKeyId, out var trustedKey) ||
                IsRevoked(trustedKey, nowUtc))
            {
                return new(
                    DeveloperReceiptAuthenticationRuntimeCondition.SigningKeyInactive,
                    trustBundleSequence,
                    trustBundleValidUntilUtc,
                    trustedKey?.RevokedAtUtc);
            }

            return new(
                DeveloperReceiptAuthenticationRuntimeCondition.Ready,
                trustBundleSequence,
                trustBundleValidUntilUtc,
                trustedKey.RevokedAtUtc);
        }
    }

    public static EcdsaDeveloperReceiptAuthenticator Load(
        DeveloperReceiptAuthenticationOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.HasCompleteSettings() ||
            !string.Equals(
                options.Provider,
                DeveloperReceiptAuthenticationOptions.LocalPemProvider,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Developer receipt authentication configuration is incomplete.");
        }

        var clock = timeProvider ?? TimeProvider.System;
        var nowUtc = clock.GetUtcNow();
        var trustBundleBytes = ReadStableRegularFile(
            options.TrustBundlePath,
            MaximumTrustBundleBytes,
            "trust bundle");
        try
        {
            ValidatePinnedDigest(trustBundleBytes, options.TrustBundleSha256);
            var bundle = ParseTrustBundle(
                trustBundleBytes,
                options.MinimumTrustBundleSequence,
                nowUtc);
            var signingKeyBytes = ReadStableRegularFile(
                options.SigningKeyPath,
                MaximumSigningKeyBytes,
                "signing key");
            ECDsa? privateKey = null;
            try
            {
                privateKey = ImportPrivateKey(signingKeyBytes);
                var publicKey = privateKey.ExportSubjectPublicKeyInfo();
                try
                {
                    var keyId = ComputeKeyId(publicKey);
                    if (!bundle.Keys.TryGetValue(keyId, out var trustedKey) ||
                        IsRevoked(trustedKey, nowUtc) ||
                        !CryptographicOperations.FixedTimeEquals(
                            SHA256.HashData(publicKey),
                            SHA256.HashData(trustedKey.SubjectPublicKeyInfo)))
                    {
                        throw new InvalidOperationException(
                            "Developer receipt signing key is not an active member of the pinned trust bundle.");
                    }

                    var result = new EcdsaDeveloperReceiptAuthenticator(
                        privateKey,
                        keyId,
                        bundle.Keys,
                        bundle.BundleSequence,
                        bundle.ValidFromUtc,
                        bundle.ValidUntilUtc,
                        clock);
                    privateKey = null;
                    return result;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(publicKey);
                }
            }
            finally
            {
                privateKey?.Dispose();
                CryptographicOperations.ZeroMemory(signingKeyBytes);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(trustBundleBytes);
        }
    }

    internal long TrustBundleSequence => trustBundleSequence;

    internal static EcdsaDeveloperReceiptAuthenticator LoadVerificationOnly(
        DeveloperReceiptAuthenticationOptions options,
        string signingKeyId,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.HasCompleteSettings() ||
            !string.Equals(
                options.Provider,
                DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider,
                StringComparison.Ordinal) ||
            !IsCanonicalKeyId(signingKeyId))
        {
            throw new InvalidOperationException(
                "Developer receipt authentication configuration is incomplete.");
        }

        var clock = timeProvider ?? TimeProvider.System;
        var nowUtc = clock.GetUtcNow();
        var trustBundleBytes = ReadStableRegularFile(
            options.TrustBundlePath,
            MaximumTrustBundleBytes,
            "trust bundle");
        try
        {
            ValidatePinnedDigest(trustBundleBytes, options.TrustBundleSha256);
            var bundle = ParseTrustBundle(
                trustBundleBytes,
                options.MinimumTrustBundleSequence,
                nowUtc);
            if (!bundle.Keys.TryGetValue(signingKeyId, out var trustedKey) ||
                IsRevoked(trustedKey, nowUtc))
            {
                throw new InvalidOperationException(
                    "Developer receipt external signing key is not an active member of the pinned trust bundle.");
            }

            return new EcdsaDeveloperReceiptAuthenticator(
                signingKey: null,
                signingKeyId,
                bundle.Keys,
                bundle.BundleSequence,
                bundle.ValidFromUtc,
                bundle.ValidUntilUtc,
                clock);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(trustBundleBytes);
        }
    }

    public DeveloperReceiptAuthentication Sign(
        string receiptDomain,
        ReadOnlySpan<byte> receiptSubject)
    {
        ThrowIfDisposed();
        if (signingKey is null)
            throw new InvalidOperationException("Developer receipt signer is verification-only.");
        ValidateReceiptInput(receiptDomain, receiptSubject);
        EnsureSigningKeyCurrentlyActive();

        var authentication = new DeveloperReceiptAuthentication(
            AuthenticationContractId,
            Algorithm,
            signingKeyId,
            trustBundleSequence,
            string.Empty);
        var signatureInput = CreateSignatureInput(receiptDomain, authentication, receiptSubject);
        byte[]? signature = null;
        try
        {
            lock (signingGate)
            {
                // Admission before waiting cannot authorize crypto after trust has expired.
                EnsureSigningKeyCurrentlyActive();
                signature = signingKey.SignData(
                    signatureInput,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
                if (signature.Length != 64)
                    throw new CryptographicException("Developer receipt signature has an invalid size.");
                var result = authentication with { SignatureBase64 = Convert.ToBase64String(signature) };

                // Crypto completion is not permission to publish under stale or disposed trust.
                EnsureSigningKeyCurrentlyActive();
                return result;
            }
        }
        finally
        {
            if (signature is not null)
                CryptographicOperations.ZeroMemory(signature);
            CryptographicOperations.ZeroMemory(signatureInput);
        }
    }

    public bool Verify(
        string receiptDomain,
        DeveloperReceiptAuthentication authentication,
        ReadOnlySpan<byte> receiptSubject)
    {
        if (disposed || authentication is null)
            return false;
        try
        {
            ValidateReceiptInput(receiptDomain, receiptSubject);
            var nowUtc = timeProvider.GetUtcNow();
            EnsureBundleCurrentlyValid(nowUtc);
            if (!HasCanonicalAuthentication(authentication) ||
                authentication.TrustBundleSequence > trustBundleSequence ||
                !trustedKeys.TryGetValue(authentication.KeyId, out var trustedKey) ||
                IsRevoked(trustedKey, nowUtc))
            {
                return false;
            }

            var signature = DecodeCanonicalBase64(authentication.SignatureBase64, 64);
            if (signature is null) return false;
            var signatureInput = CreateSignatureInput(
                receiptDomain,
                authentication with { SignatureBase64 = string.Empty },
                receiptSubject);
            try
            {
                using var key = ECDsa.Create();
                key.ImportSubjectPublicKeyInfo(trustedKey.SubjectPublicKeyInfo, out var bytesRead);
                if (bytesRead != trustedKey.SubjectPublicKeyInfo.Length ||
                    !string.Equals(
                        key.ExportParameters(false).Curve.Oid.Value,
                        P256Oid,
                        StringComparison.Ordinal))
                {
                    return false;
                }
                return key.VerifyData(
                    signatureInput,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(signature);
                CryptographicOperations.ZeroMemory(signatureInput);
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException or CryptographicException or InvalidOperationException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (signingGate)
        {
            if (disposed) return;
            disposed = true;
            signingKey?.Dispose();
        }
    }

    private static TrustBundle ParseTrustBundle(
        ReadOnlySpan<byte> bytes,
        long minimumSequence,
        DateTimeOffset nowUtc)
    {
        EnsureNoDuplicateProperties(bytes);
        TrustBundleDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<TrustBundleDocument>(bytes, SerializerOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                "Developer receipt trust bundle JSON is invalid.",
                exception);
        }

        if (document is null ||
            !string.Equals(document.SchemaVersion, TrustBundleSchemaVersion, StringComparison.Ordinal) ||
            document.BundleSequence < minimumSequence ||
            document.ValidFromUtc.Offset != TimeSpan.Zero ||
            document.ValidUntilUtc.Offset != TimeSpan.Zero ||
            document.ValidFromUtc >= document.ValidUntilUtc ||
            nowUtc < document.ValidFromUtc ||
            nowUtc >= document.ValidUntilUtc ||
            document.Keys is null ||
            document.Keys.Count is <= 0 or > MaximumTrustedKeys)
        {
            throw new InvalidOperationException("Developer receipt trust bundle is invalid or inactive.");
        }

        var keys = new Dictionary<string, TrustedPublicKey>(StringComparer.Ordinal);
        foreach (var candidate in document.Keys)
        {
            if (candidate is null ||
                !IsCanonicalKeyId(candidate.KeyId) ||
                !string.Equals(candidate.Algorithm, Algorithm, StringComparison.Ordinal) ||
                candidate.RevokedAtUtc is { } revokedAtUtc && revokedAtUtc.Offset != TimeSpan.Zero)
            {
                throw new InvalidOperationException("Developer receipt trust bundle contains an invalid key.");
            }
            var publicKey = DecodeCanonicalBase64(
                candidate.PublicKeySubjectPublicKeyInfoBase64,
                expectedBytes: null);
            if (publicKey is null || publicKey.Length is <= 0 or > 1024)
                throw new InvalidOperationException("Developer receipt trust bundle contains an invalid public key.");
            try
            {
                using var key = ECDsa.Create();
                key.ImportSubjectPublicKeyInfo(publicKey, out var bytesRead);
                var canonical = key.ExportSubjectPublicKeyInfo();
                try
                {
                    if (bytesRead != publicKey.Length ||
                        !CryptographicOperations.FixedTimeEquals(publicKey, canonical) ||
                        !string.Equals(
                            key.ExportParameters(false).Curve.Oid.Value,
                            P256Oid,
                            StringComparison.Ordinal) ||
                        !string.Equals(candidate.KeyId, ComputeKeyId(canonical), StringComparison.Ordinal) ||
                        !keys.TryAdd(
                            candidate.KeyId,
                            new TrustedPublicKey(canonical.ToArray(), candidate.RevokedAtUtc)))
                    {
                        throw new InvalidOperationException(
                            "Developer receipt trust bundle contains a non-canonical or duplicate key.");
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(canonical);
                }
            }
            catch (CryptographicException exception)
            {
                throw new InvalidOperationException(
                    "Developer receipt trust bundle contains an invalid public key.",
                    exception);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(publicKey);
            }
        }

        return new TrustBundle(
            document.BundleSequence,
            document.ValidFromUtc,
            document.ValidUntilUtc,
            keys);
    }

    private static ECDsa ImportPrivateKey(ReadOnlySpan<byte> pemBytes)
    {
        char[]? chars = null;
        byte[]? keyBytes = null;
        try
        {
            chars = new char[Encoding.UTF8.GetCharCount(pemBytes)];
            _ = Encoding.UTF8.GetChars(pemBytes, chars);
            if (!PemEncoding.TryFind(chars, out var fields) ||
                !chars.AsSpan(fields.Label).SequenceEqual("PRIVATE KEY".AsSpan()) ||
                chars.AsSpan(0, fields.Location.Start.GetOffset(chars.Length)).Trim().Length != 0 ||
                chars.AsSpan(fields.Location.End.GetOffset(chars.Length)).Trim().Length != 0)
            {
                throw new InvalidOperationException(
                    "Developer receipt signing key must contain exactly one PKCS#8 PRIVATE KEY PEM block.");
            }

            var base64 = chars.AsSpan(fields.Base64Data);
            keyBytes = new byte[(base64.Length * 3 / 4) + 3];
            if (!Convert.TryFromBase64Chars(base64, keyBytes, out var bytesWritten))
                throw new InvalidOperationException("Developer receipt signing key PEM is invalid.");

            var key = ECDsa.Create();
            try
            {
                key.ImportPkcs8PrivateKey(keyBytes.AsSpan(0, bytesWritten), out var bytesRead);
                if (bytesRead != bytesWritten ||
                    !string.Equals(
                        key.ExportParameters(false).Curve.Oid.Value,
                        P256Oid,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "Developer receipt signing key must be an ECDSA P-256 PKCS#8 key.");
                }
                return key;
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidOperationException(
                "Developer receipt signing key PEM is not valid UTF-8.",
                exception);
        }
        catch (CryptographicException exception)
        {
            throw new InvalidOperationException(
                "Developer receipt signing key is invalid.",
                exception);
        }
        finally
        {
            if (chars is not null) Array.Clear(chars);
            if (keyBytes is not null) CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    internal static byte[] CreateSignatureInput(
        string receiptDomain,
        DeveloperReceiptAuthentication authentication,
        ReadOnlySpan<byte> receiptSubject)
    {
        var writer = new ArrayBufferWriter<byte>(receiptSubject.Length + 512);
        WriteField(writer, AuthenticationDomain);
        WriteField(writer, Encoding.UTF8.GetBytes(AuthenticationContractId));
        WriteField(writer, Encoding.UTF8.GetBytes(Algorithm));
        WriteField(writer, Encoding.ASCII.GetBytes(authentication.KeyId));
        WriteField(
            writer,
            Encoding.ASCII.GetBytes(
                authentication.TrustBundleSequence.ToString(CultureInfo.InvariantCulture)));
        WriteField(writer, Encoding.UTF8.GetBytes(receiptDomain));
        WriteField(writer, receiptSubject);
        return writer.WrittenSpan.ToArray();
    }

    private static void WriteField(ArrayBufferWriter<byte> writer, ReadOnlySpan<byte> value)
    {
        var lengthBytes = Encoding.ASCII.GetBytes(
            value.Length.ToString(CultureInfo.InvariantCulture));
        Write(writer, lengthBytes);
        Write(writer, ":"u8);
        Write(writer, value);
    }

    private static void Write(ArrayBufferWriter<byte> writer, ReadOnlySpan<byte> value)
    {
        value.CopyTo(writer.GetSpan(value.Length));
        writer.Advance(value.Length);
    }

    internal static void ValidateReceiptInput(string receiptDomain, ReadOnlySpan<byte> receiptSubject)
    {
        if (string.IsNullOrWhiteSpace(receiptDomain) ||
            receiptDomain.Length > 128 ||
            !receiptDomain.All(IsReceiptDomainCharacter))
        {
            throw new ArgumentException("Developer receipt domain is not canonical.", nameof(receiptDomain));
        }
        if (receiptSubject.IsEmpty || receiptSubject.Length > 16 * 1024)
            throw new ArgumentOutOfRangeException(nameof(receiptSubject));
    }

    private static bool IsReceiptDomainCharacter(char value) =>
        value is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '/';

    private static bool HasCanonicalAuthentication(DeveloperReceiptAuthentication authentication) =>
        string.Equals(authentication.ContractId, AuthenticationContractId, StringComparison.Ordinal) &&
        string.Equals(authentication.Algorithm, Algorithm, StringComparison.Ordinal) &&
        IsCanonicalKeyId(authentication.KeyId) &&
        authentication.TrustBundleSequence > 0;

    private static bool IsCanonicalKeyId(string? value) =>
        value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string ComputeKeyId(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();

    private static bool IsRevoked(TrustedPublicKey key, DateTimeOffset nowUtc) =>
        key.RevokedAtUtc is { } revokedAtUtc && nowUtc >= revokedAtUtc;

    private void EnsureSigningKeyCurrentlyActive()
    {
        ThrowIfDisposed();
        var nowUtc = timeProvider.GetUtcNow();
        // A custom clock can reentrantly dispose the signer while sampling time.
        ThrowIfDisposed();
        EnsureBundleCurrentlyValid(nowUtc);
        if (!trustedKeys.TryGetValue(signingKeyId, out var trustedKey) ||
            IsRevoked(trustedKey, nowUtc))
        {
            throw new InvalidOperationException(
                "Developer receipt signing key is not active in the current trust bundle.");
        }
    }

    private void EnsureBundleCurrentlyValid(DateTimeOffset nowUtc)
    {
        if (nowUtc < trustBundleValidFromUtc || nowUtc >= trustBundleValidUntilUtc)
            throw new InvalidOperationException("Developer receipt trust bundle is not currently valid.");
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    private static void ValidatePinnedDigest(ReadOnlySpan<byte> bytes, string expectedSha256)
    {
        if (!IsCanonicalKeyId(expectedSha256) ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(bytes),
                Convert.FromHexString(expectedSha256)))
        {
            throw new InvalidOperationException(
                "Developer receipt trust bundle does not match its pinned SHA-256 digest.");
        }
    }

    private static byte[] ReadStableRegularFile(
        string path,
        int maximumBytes,
        string artifactKind)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException(
                $"Developer receipt {artifactKind} path must be an absolute path.");
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(
                Path.TrimEndingDirectorySeparator(fullPath),
                Path.TrimEndingDirectorySeparator(path),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Developer receipt {artifactKind} path must be canonical.");
        }

        EnsureNoReparsePoints(fullPath, artifactKind);
        var first = ReadOnce(fullPath, maximumBytes, artifactKind);
        EnsureNoReparsePoints(fullPath, artifactKind);
        var second = ReadOnce(fullPath, maximumBytes, artifactKind);
        if (first.Length != second.Length ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(first),
                SHA256.HashData(second)))
        {
            CryptographicOperations.ZeroMemory(first);
            CryptographicOperations.ZeroMemory(second);
            throw new InvalidOperationException(
                $"Developer receipt {artifactKind} changed while it was read.");
        }
        CryptographicOperations.ZeroMemory(first);
        return second;
    }

    private static byte[] ReadOnce(string path, int maximumBytes, string artifactKind)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 16 * 1024,
                FileOptions.SequentialScan);
            if (stream.Length is <= 0 || stream.Length > maximumBytes)
                throw new InvalidOperationException(
                    $"Developer receipt {artifactKind} size is outside the production limit.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw new InvalidOperationException(
                    $"Developer receipt {artifactKind} changed while it was read.");
            }
            return bytes;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException or
            ArgumentException)
        {
            throw new InvalidOperationException(
                $"Developer receipt {artifactKind} could not be read.",
                exception);
        }
    }

    private static void EnsureNoReparsePoints(string path, string artifactKind)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"Developer receipt {artifactKind} file does not exist.");
        var file = new FileInfo(path);
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException(
                $"Developer receipt {artifactKind} cannot be a reparse point.");
        var directory = file.Directory;
        while (directory is not null)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(
                    $"Developer receipt {artifactKind} path cannot traverse a reparse point.");
            directory = directory.Parent;
        }
    }

    private static byte[]? DecodeCanonicalBase64(string? value, int? expectedBytes)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096)
            return null;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
        if ((expectedBytes is int length && bytes.Length != length) ||
            !string.Equals(Convert.ToBase64String(bytes), value, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(bytes);
            return null;
        }
        return bytes;
    }

    private static void EnsureNoDuplicateProperties(ReadOnlySpan<byte> bytes)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                bytes.ToArray(),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 16
                });
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                "Developer receipt trust bundle JSON is invalid.",
                exception);
        }
        using (document)
        {
            EnsureNoDuplicateProperties(document.RootElement);
        }
    }

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw new InvalidOperationException(
                            "Developer receipt trust bundle contains a duplicate JSON property.");
                    EnsureNoDuplicateProperties(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    EnsureNoDuplicateProperties(item);
                break;
        }
    }

    private sealed record TrustedPublicKey(
        byte[] SubjectPublicKeyInfo,
        DateTimeOffset? RevokedAtUtc);

    private sealed record TrustBundle(
        long BundleSequence,
        DateTimeOffset ValidFromUtc,
        DateTimeOffset ValidUntilUtc,
        IReadOnlyDictionary<string, TrustedPublicKey> Keys);

    private sealed class TrustBundleDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public long BundleSequence { get; init; }
        public DateTimeOffset ValidFromUtc { get; init; }
        public DateTimeOffset ValidUntilUtc { get; init; }
        public IReadOnlyList<TrustedKeyDocument?>? Keys { get; init; }
    }

    private sealed class TrustedKeyDocument
    {
        public string KeyId { get; init; } = string.Empty;
        public string Algorithm { get; init; } = string.Empty;
        public string PublicKeySubjectPublicKeyInfoBase64 { get; init; } = string.Empty;
        public DateTimeOffset? RevokedAtUtc { get; init; }
    }
}
