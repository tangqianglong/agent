using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.EventArchive;

namespace CodingAgent.EventArchiveRestore;

internal static class EventArchiveRestoreCrypto
{
    private static readonly byte[] SemanticEntryContext = Encoding.UTF8.GetBytes(
        "coding-agent-event-archive-restore/semantic-entry/v1");
    private static readonly byte[] SemanticAggregateContext = Encoding.UTF8.GetBytes(
        "coding-agent-event-archive-restore/semantic-aggregate/v1");
    private static readonly byte[] TargetIdentityContext = Encoding.UTF8.GetBytes(
        "coding-agent-event-archive-restore/target-identity/v1");

    public static byte[] LoadKey(string environmentVariable, string purpose)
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
                $"Environment variable {environmentVariable} must contain a base64-encoded 256-bit {purpose} key.",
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
            throw new EventArchiveReadWriteException($"The {purpose} key must not be the all-zero test value.");
        }
        return key;
    }

    public static EventArchiveRestoreSemanticEntry CreateSemanticEntry(
        byte[] evidenceKey,
        EventArchiveEnvelope envelope)
    {
        var snapshotBytes = JsonSerializer.SerializeToUtf8Bytes(
            envelope.Snapshot,
            EventArchiveJson.CreatePersistenceOptions());
        var derivedKey = HMACSHA256.HashData(evidenceKey, SemanticEntryContext);
        try
        {
            using var hmac = new HMACSHA256(derivedKey);
            AppendLengthPrefixed(hmac, envelope.Snapshot.Job.JobId.ToByteArray());
            Span<byte> timestamp = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(timestamp, envelope.EligibilityTimestampUtc.UtcTicks);
            AppendLengthPrefixed(hmac, timestamp);
            AppendLengthPrefixed(hmac, snapshotBytes);
            hmac.TransformFinalBlock([], 0, 0);
            return new EventArchiveRestoreSemanticEntry(
                envelope.Snapshot.Job.JobId,
                envelope.EligibilityTimestampUtc,
                Convert.ToHexString(hmac.Hash!),
                envelope.Snapshot.Events.LongCount());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(snapshotBytes);
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    public static string ComputeSemanticAggregate(
        byte[] evidenceKey,
        IReadOnlyList<EventArchiveRestoreSemanticEntry> entries)
    {
        if (entries.Select(entry => entry.JobId).Distinct().Count() != entries.Count)
            throw new EventArchiveIntegrityException("Restore semantic evidence contains duplicate Job identifiers.");

        var derivedKey = HMACSHA256.HashData(evidenceKey, SemanticAggregateContext);
        try
        {
            using var hmac = new HMACSHA256(derivedKey);
            Span<byte> count = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(count, entries.Count);
            AppendLengthPrefixed(hmac, count);
            Span<byte> timestamp = stackalloc byte[sizeof(long)];
            Span<byte> events = stackalloc byte[sizeof(long)];
            foreach (var entry in entries
                         .OrderBy(item => item.EligibilityTimestampUtc)
                         .ThenBy(item => item.JobId))
            {
                AppendLengthPrefixed(hmac, entry.JobId.ToByteArray());
                BinaryPrimitives.WriteInt64BigEndian(timestamp, entry.EligibilityTimestampUtc.UtcTicks);
                AppendLengthPrefixed(hmac, timestamp);
                BinaryPrimitives.WriteInt64BigEndian(events, entry.EventCount);
                AppendLengthPrefixed(hmac, events);
                AppendLengthPrefixed(hmac, Convert.FromHexString(entry.SnapshotHmacSha256));
            }
            hmac.TransformFinalBlock([], 0, 0);
            return Convert.ToHexString(hmac.Hash!);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    public static string ComputeTargetIdentity(byte[] evidenceKey, string material)
    {
        var bytes = Encoding.UTF8.GetBytes(material);
        var derivedKey = HMACSHA256.HashData(evidenceKey, TargetIdentityContext);
        try
        {
            return Convert.ToHexString(HMACSHA256.HashData(derivedKey, bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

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
