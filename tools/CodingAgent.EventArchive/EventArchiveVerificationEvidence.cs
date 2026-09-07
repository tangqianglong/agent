using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodingAgent.EventArchive;

internal static class EventArchiveVerificationEvidenceWriter
{
    public const string SchemaVersion = "coding-agent-event-archive-verification-evidence/v1";
    public const string AuthenticationAlgorithm = "HMAC-SHA256 labeled derivation/v1";
    private const string AuthenticationLabel = "coding-agent-event-archive-verification-evidence/authentication/v1";

    public static byte[] LoadAuthenticationKey(string environmentVariable)
    {
        var encoded = Environment.GetEnvironmentVariable(environmentVariable);
        if (string.IsNullOrWhiteSpace(encoded))
        {
            throw new EventArchiveReadWriteException(
                $"Environment variable {environmentVariable} is missing or empty.");
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new EventArchiveReadWriteException(
                $"Environment variable {environmentVariable} must contain a base64-encoded 256-bit evidence key.",
                exception);
        }

        if (key.Length != EventArchiveCrypto.KeyBytes)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new EventArchiveReadWriteException(
                $"Environment variable {environmentVariable} must contain exactly 32 decoded bytes.");
        }
        if (key.All(value => value == 0))
        {
            CryptographicOperations.ZeroMemory(key);
            throw new EventArchiveReadWriteException("The verification evidence key must not be the all-zero test value.");
        }

        return key;
    }

    public static async Task<EventArchiveVerificationEvidence> WriteAsync(
        EventArchiveOptions options,
        EventArchiveVerificationResult verification,
        byte[] archiveKey,
        byte[]? evidenceKey,
        CancellationToken cancellationToken)
    {
        if (!verification.Report.Integrity.IsClean ||
            string.IsNullOrWhiteSpace(verification.ArchiveContentTreeSha256) ||
            verification.ArchiveContentTreeEntries <= 0)
        {
            throw new EventArchiveIntegrityException(
                "Detached verification evidence is written only for a clean, complete archive verification.");
        }
        if (string.IsNullOrWhiteSpace(options.EvidencePath))
            throw new ArgumentException("A verification evidence output path is required.", nameof(options));
        if (evidenceKey is not null && CryptographicOperations.FixedTimeEquals(archiveKey, evidenceKey))
        {
            throw new EventArchiveIntegrityException(
                "The verification evidence key must be distinct from the archive encryption key.");
        }

        var verifier = await CreateVerifierIdentityAsync(cancellationToken);
        var authenticated = evidenceKey is not null;
        var limitations = authenticated
            ? new[]
            {
                "This evidence attests one read-only verification pass and does not prove later archive immutability.",
                "HMAC authentication depends on separate external key custody and is not a public-signature attestation.",
                "This evidence does not replace immutable storage, isolated restore, semantic comparison, or KMS/HSM controls."
            }
            : new[]
            {
                "This evidence attests one read-only verification pass and does not prove later archive immutability.",
                "This evidence is not authenticated; protect it independently or supply --evidence-key-env.",
                "This evidence does not replace immutable storage, isolated restore, semantic comparison, or KMS/HSM controls."
            };
        var unsigned = new EventArchiveVerificationEvidenceUnsigned(
            SchemaVersion,
            Guid.NewGuid(),
            verification.VerifiedAtUtc,
            new EventArchiveVerificationSubject(
                verification.Report.ArchiveId,
                verification.ManifestSchemaVersion,
                verification.ManifestSha256,
                verification.ArchiveContentTreeSha256,
                verification.ArchiveContentTreeEntries,
                verification.ArchiveKeyId),
            verifier,
            verification.Report,
            limitations);

        var authentication = authenticated
            ? ComputeAuthentication(unsigned, evidenceKey!)
            : new EventArchiveVerificationEvidenceAuthentication(
                IsAuthenticated: false,
                Algorithm: "none",
                KeyId: null,
                EvidenceHmacSha256: null);
        var evidence = new EventArchiveVerificationEvidence(
            unsigned.SchemaVersion,
            unsigned.EvidenceId,
            unsigned.VerifiedAtUtc,
            unsigned.Subject,
            unsigned.Verifier,
            unsigned.Verification,
            unsigned.Limitations,
            authentication);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            evidence,
            EventArchiveJson.CreatePersistenceOptions(indented: true));
        try
        {
            await EventArchivePathSafety.WriteDetachedFileAtomicallyAsync(
                options.ArchivePath,
                options.EvidencePath,
                bytes,
                cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        return evidence;
    }

    public static bool VerifyAuthentication(
        EventArchiveVerificationEvidence evidence,
        byte[] key)
    {
        if (!string.Equals(evidence.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !evidence.Authentication.IsAuthenticated ||
            !string.Equals(evidence.Authentication.Algorithm, AuthenticationAlgorithm, StringComparison.Ordinal) ||
            evidence.Authentication.KeyId is null ||
            evidence.Authentication.EvidenceHmacSha256 is null)
        {
            return false;
        }

        var unsigned = new EventArchiveVerificationEvidenceUnsigned(
            evidence.SchemaVersion,
            evidence.EvidenceId,
            evidence.VerifiedAtUtc,
            evidence.Subject,
            evidence.Verifier,
            evidence.Verification,
            evidence.Limitations);
        var expected = ComputeAuthentication(unsigned, key);
        return string.Equals(evidence.Authentication.KeyId, expected.KeyId, StringComparison.Ordinal) &&
               EventArchiveCrypto.FixedTimeEqualsHex(
                   evidence.Authentication.EvidenceHmacSha256,
                   expected.EvidenceHmacSha256!);
    }

    private static EventArchiveVerificationEvidenceAuthentication ComputeAuthentication(
        EventArchiveVerificationEvidenceUnsigned evidence,
        byte[] key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            evidence,
            EventArchiveJson.CreatePersistenceOptions());
        var label = Encoding.UTF8.GetBytes(AuthenticationLabel);
        var derivedKey = HMACSHA256.HashData(key, label);
        byte[]? digest = null;
        try
        {
            digest = HMACSHA256.HashData(derivedKey, payload);
            return new EventArchiveVerificationEvidenceAuthentication(
                IsAuthenticated: true,
                AuthenticationAlgorithm,
                EventArchiveCrypto.ComputeKeyId(key),
                Convert.ToHexString(digest));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
            CryptographicOperations.ZeroMemory(label);
            CryptographicOperations.ZeroMemory(derivedKey);
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
        }
    }

    internal static async Task<EventArchiveVerifierIdentity> CreateVerifierIdentityAsync(
        CancellationToken cancellationToken)
    {
        var assembly = typeof(EventArchiveVerificationEvidenceWriter).Assembly;
        var artifactPath = assembly.Location;
        if (string.IsNullOrWhiteSpace(artifactPath) || !File.Exists(artifactPath))
        {
            if (Assembly.GetEntryAssembly() == assembly &&
                Environment.ProcessPath is { Length: > 0 } processPath &&
                File.Exists(processPath))
            {
                artifactPath = processPath;
            }
            else
            {
                throw new EventArchiveReadWriteException(
                    "The verifier executable or assembly could not be identified for evidence generation.");
            }
        }

        var firstDigest = await HashVerifierArtifactAsync(artifactPath, cancellationToken);
        var secondDigest = await HashVerifierArtifactAsync(artifactPath, cancellationToken);
        if (!EventArchiveCrypto.FixedTimeEqualsHex(firstDigest, secondDigest))
        {
            throw new EventArchiveIntegrityException(
                "The verifier artifact changed while its evidence identity was being computed.");
        }

        var assemblyName = assembly.GetName();
        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? assemblyName.Version?.ToString() ?? "unknown";
        return new EventArchiveVerifierIdentity(
            VerificationSchemaVersion: EventArchiveCreator.VerificationSchemaVersion,
            AssemblyName: assemblyName.Name ?? "CodingAgent.EventArchive",
            InformationalVersion: informationalVersion,
            ArtifactName: Path.GetFileName(artifactPath),
            ArtifactSha256: secondDigest);
    }

    private static async Task<string> HashVerifierArtifactAsync(
        string artifactPath,
        CancellationToken cancellationToken)
    {
        var fileOptions = new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };
        try
        {
            await using var stream = new FileStream(artifactPath, fileOptions);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new EventArchiveReadWriteException("The verifier artifact could not be hashed.", exception);
        }
    }
}

internal static class EventArchiveContentTree
{
    private static readonly byte[] Context = Encoding.UTF8.GetBytes(
        "coding-agent-event-archive/content-tree/v1");

    public static string Compute(IEnumerable<EventArchiveContentTreeEntry> entries)
    {
        var ordered = entries.OrderBy(entry => entry.RelativePath, StringComparer.Ordinal).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendLengthPrefixed(hash, Context);
        AppendInt32(hash, ordered.Length);
        foreach (var entry in ordered)
        {
            AppendLengthPrefixed(hash, Encoding.UTF8.GetBytes(entry.RelativePath));
            AppendLengthPrefixed(hash, Convert.FromHexString(entry.Sha256));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void AppendLengthPrefixed(IncrementalHash hash, ReadOnlySpan<byte> value)
    {
        AppendInt32(hash, value.Length);
        hash.AppendData(value);
    }
}

internal sealed record EventArchiveContentTreeEntry(string RelativePath, string Sha256);

