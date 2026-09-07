using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodingAgent.EventArchive;

internal static class EventArchiveCrypto
{
    public const string EncryptionAlgorithm = "AES-256-GCM";
    public const string KeyDerivation = "HMAC-SHA256 labeled derivation/v1";
    public const string Compression = "gzip";
    public const int KeyBytes = 32;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;

    public static byte[] LoadMasterKey(string environmentVariable)
    {
        var encoded = Environment.GetEnvironmentVariable(environmentVariable);
        if (string.IsNullOrWhiteSpace(encoded))
            throw new EventArchiveReadWriteException(
                $"Environment variable {environmentVariable} is missing or empty.");

        byte[] key;
        try
        {
            key = Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new EventArchiveReadWriteException(
                $"Environment variable {environmentVariable} must contain a base64-encoded 256-bit key.",
                exception);
        }

        if (key.Length != KeyBytes)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new EventArchiveReadWriteException(
                $"Environment variable {environmentVariable} must contain exactly 32 decoded bytes.");
        }
        if (key.All(value => value == 0))
        {
            CryptographicOperations.ZeroMemory(key);
            throw new EventArchiveReadWriteException("The archive key must not be the all-zero test value.");
        }

        return key;
    }

    public static string ComputeKeyId(ReadOnlySpan<byte> masterKey)
    {
        var digest = SHA256.HashData(masterKey);
        try
        {
            return Convert.ToHexString(digest.AsSpan(0, 16));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    public static byte[] Compress(ReadOnlySpan<byte> plaintext)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(plaintext);
        return output.ToArray();
    }

    public static byte[] DecompressBounded(byte[] compressed, int maximumBytes)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: false);
        using var output = new MemoryStream(Math.Min(maximumBytes, 1024 * 1024));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = gzip.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            if (output.Length + read > maximumBytes)
                throw new EventArchiveIntegrityException(
                    $"A decrypted archive record exceeds the configured {maximumBytes} byte limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    public static EventArchiveEncryptedPayload Encrypt(
        ReadOnlySpan<byte> masterKey,
        Guid archiveId,
        int segmentIndex,
        ReadOnlySpan<byte> compressed,
        long plaintextBytes)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var ciphertext = new byte[compressed.Length];
        var tag = new byte[TagBytes];
        var segmentKey = DeriveKey(masterKey, SegmentEncryptionLabel(archiveId, segmentIndex));
        try
        {
            using var aes = new AesGcm(segmentKey, TagBytes);
            aes.Encrypt(
                nonce,
                compressed,
                ciphertext,
                tag,
                BuildAdditionalAuthenticatedData(archiveId, segmentIndex, plaintextBytes, compressed.Length));
            return new EventArchiveEncryptedPayload(ciphertext, nonce, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(segmentKey);
        }
    }

    public static byte[] Decrypt(
        ReadOnlySpan<byte> masterKey,
        Guid archiveId,
        EventArchiveSegment segment,
        ReadOnlySpan<byte> ciphertext)
    {
        byte[] nonce;
        byte[] tag;
        try
        {
            nonce = Convert.FromBase64String(segment.NonceBase64);
            tag = Convert.FromBase64String(segment.TagBase64);
        }
        catch (FormatException exception)
        {
            throw new EventArchiveIntegrityException("An archive segment contains invalid nonce or tag encoding.", exception);
        }
        if (nonce.Length != NonceBytes || tag.Length != TagBytes)
            throw new EventArchiveIntegrityException("An archive segment contains an invalid AES-GCM nonce or tag length.");

        var plaintext = new byte[ciphertext.Length];
        var segmentKey = DeriveKey(masterKey, SegmentEncryptionLabel(archiveId, segment.Index));
        try
        {
            using var aes = new AesGcm(segmentKey, TagBytes);
            aes.Decrypt(
                nonce,
                ciphertext,
                tag,
                plaintext,
                BuildAdditionalAuthenticatedData(
                    archiveId,
                    segment.Index,
                    segment.PlaintextBytes,
                    segment.CompressedBytes));
            return plaintext;
        }
        catch (AuthenticationTagMismatchException exception)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new EventArchiveAuthenticationException("AES-GCM authentication failed for an archive segment.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(segmentKey);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    public static string ComputeManifestAuthentication(
        ReadOnlySpan<byte> masterKey,
        EventArchiveManifestUnsigned manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            manifest,
            EventArchiveJson.CreatePersistenceOptions());
        return ComputeLabeledHmacHex(masterKey, "manifest-authentication/v1", bytes);
    }

    public static string ComputeSourceSnapshotHmac(
        ReadOnlySpan<byte> masterKey,
        IEnumerable<EventArchiveSourceSnapshotEntry> entries)
    {
        var key = DeriveKey(masterKey, "source-snapshot/v1");
        try
        {
            using var hmac = new HMACSHA256(key);
            Span<byte> timestampBytes = stackalloc byte[sizeof(long)];
            foreach (var entry in entries.OrderBy(item => item.EligibilityTimestampUtc).ThenBy(item => item.JobId))
            {
                AppendLengthPrefixed(hmac, entry.JobId.ToByteArray());
                BinaryPrimitives.WriteInt64BigEndian(timestampBytes, entry.EligibilityTimestampUtc.UtcTicks);
                AppendLengthPrefixed(hmac, timestampBytes);
                AppendLengthPrefixed(hmac, Convert.FromHexString(entry.PlaintextSha256));
            }
            hmac.TransformFinalBlock([], 0, 0);
            return Convert.ToHexString(hmac.Hash!);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static string ComputeSegmentPlaintextHmac(
        ReadOnlySpan<byte> masterKey,
        Guid archiveId,
        int segmentIndex,
        ReadOnlySpan<byte> bytes) =>
        ComputeLabeledHmacHex(masterKey, $"segment-plaintext/v1/{archiveId:N}/{segmentIndex}", bytes);

    public static string ComputeSegmentCompressedHmac(
        ReadOnlySpan<byte> masterKey,
        Guid archiveId,
        int segmentIndex,
        ReadOnlySpan<byte> bytes) =>
        ComputeLabeledHmacHex(masterKey, $"segment-compressed/v1/{archiveId:N}/{segmentIndex}", bytes);

    public static bool FixedTimeEqualsHex(string expected, string actual)
    {
        if (expected.Length != actual.Length) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expected),
                Convert.FromHexString(actual));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string ComputeLabeledHmacHex(
        ReadOnlySpan<byte> masterKey,
        string label,
        ReadOnlySpan<byte> bytes)
    {
        var key = DeriveKey(masterKey, label);
        try
        {
            return Convert.ToHexString(HMACSHA256.HashData(key, bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(ReadOnlySpan<byte> masterKey, string label) =>
        HMACSHA256.HashData(masterKey, Encoding.UTF8.GetBytes($"coding-agent-event-archive/{label}"));

    private static byte[] BuildAdditionalAuthenticatedData(
        Guid archiveId,
        int segmentIndex,
        long plaintextBytes,
        long compressedBytes) =>
        Encoding.UTF8.GetBytes(
            $"{EventArchiveCreator.ManifestSchemaVersion}|{archiveId:N}|{segmentIndex}|{plaintextBytes}|{compressedBytes}");

    private static string SegmentEncryptionLabel(Guid archiveId, int segmentIndex) =>
        $"segment-encryption/v1/{archiveId:N}/{segmentIndex}";

    private static void AppendLengthPrefixed(HMAC hmac, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
        Append(hmac, length);
        Append(hmac, value);
    }

    private static void Append(HMAC hmac, ReadOnlySpan<byte> value)
    {
        var buffer = value.ToArray();
        try
        {
            hmac.TransformBlock(buffer, 0, buffer.Length, null, 0);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}

internal sealed record EventArchiveEncryptedPayload(byte[] Ciphertext, byte[] Nonce, byte[] Tag);
internal sealed record EventArchiveSourceSnapshotEntry(
    Guid JobId,
    DateTimeOffset EligibilityTimestampUtc,
    string PlaintextSha256);


