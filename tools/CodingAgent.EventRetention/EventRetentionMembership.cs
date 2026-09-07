using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Domain.Models;

namespace CodingAgent.EventRetention;

public sealed record EventRetentionMembershipCandidate(
    Guid JobId,
    AgentJobStatus Status,
    DateTimeOffset EligibilityTimestampUtc,
    long EventCount,
    long MinimumSequence,
    long MaximumSequence,
    long LastEventSequence);

public static class EventRetentionMembership
{
    public const string Scheme = "hmac-sha256/candidate-set-v1";
    public const int KeySizeBytes = 32;

    private static readonly byte[] CommitmentLabel =
        "coding-agent:event-retention:candidate-set:v1"u8.ToArray();
    private static readonly byte[] KeyIdLabel =
        "coding-agent:event-retention:candidate-set:key-id:v1"u8.ToArray();

    public static byte[] LoadKeyFromEnvironment(string environmentVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentVariable);
        var encoded = Environment.GetEnvironmentVariable(environmentVariable);
        if (string.IsNullOrWhiteSpace(encoded))
            throw new InvalidOperationException($"Environment variable {environmentVariable} is missing or empty.");

        byte[] key;
        try
        {
            key = Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException(
                $"Environment variable {environmentVariable} must contain a base64-encoded membership binding key.",
                exception);
        }

        if (key.Length == KeySizeBytes) return key;
        CryptographicOperations.ZeroMemory(key);
        throw new InvalidOperationException(
            $"Environment variable {environmentVariable} must decode to exactly {KeySizeBytes} bytes.");
    }

    public static string ComputeKeyId(ReadOnlySpan<byte> key)
    {
        ValidateKey(key);
        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(key, KeyIdLabel, digest);
        return Convert.ToHexString(digest[..16]);
    }

    public static string ComputeCommitment(
        ReadOnlySpan<byte> key,
        string provider,
        DateTimeOffset cutoffUtc,
        IEnumerable<EventRetentionMembershipCandidate> candidates)
    {
        ValidateKey(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(candidates);

        var ordered = candidates.OrderBy(candidate => candidate.JobId).ToArray();
        ValidateCandidates(ordered);
        var keyCopy = key.ToArray();
        try
        {
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, keyCopy);
            AppendBytes(hmac, CommitmentLabel);
            AppendString(hmac, provider);
            AppendInt64(hmac, cutoffUtc.UtcTicks);
            AppendInt64(hmac, ordered.LongLength);
            Span<byte> jobId = stackalloc byte[16];
            foreach (var candidate in ordered)
            {
                candidate.JobId.TryWriteBytes(jobId, bigEndian: true, out _);
                hmac.AppendData(jobId);
                AppendInt32(hmac, (int)candidate.Status);
                AppendInt64(hmac, candidate.EligibilityTimestampUtc.UtcTicks);
                AppendInt64(hmac, candidate.EventCount);
                AppendInt64(hmac, candidate.MinimumSequence);
                AppendInt64(hmac, candidate.MaximumSequence);
                AppendInt64(hmac, candidate.LastEventSequence);
            }
            return Convert.ToHexString(hmac.GetHashAndReset());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyCopy);
        }
    }

    public static bool FixedTimeEqualsHex(string expected, string actual)
    {
        if (!TryDecodeSha256(expected, out var expectedBytes) ||
            !TryDecodeSha256(actual, out var actualBytes))
        {
            return false;
        }
        try
        {
            return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedBytes);
            CryptographicOperations.ZeroMemory(actualBytes);
        }
    }

    public static bool IsSha256Hex(string value) =>
        value is not null && value.Length == 64 && value.All(Uri.IsHexDigit);

    public static bool IsKeyId(string value) =>
        value is not null && value.Length == 32 && value.All(Uri.IsHexDigit);

    private static void ValidateKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeySizeBytes)
            throw new ArgumentException($"A membership binding key must contain exactly {KeySizeBytes} bytes.", nameof(key));
    }

    private static void ValidateCandidates(IReadOnlyList<EventRetentionMembershipCandidate> candidates)
    {
        var seen = new HashSet<Guid>();
        foreach (var candidate in candidates)
        {
            if (candidate.JobId == Guid.Empty || !seen.Add(candidate.JobId))
                throw new InvalidOperationException("The membership candidate set contains an empty or duplicate Job identifier.");
            if (candidate.Status is not (AgentJobStatus.Succeeded or AgentJobStatus.Failed or AgentJobStatus.Cancelled))
                throw new InvalidOperationException("The membership candidate set contains a non-terminal Job.");
            if (candidate.EventCount < 0 || candidate.MinimumSequence < 0 || candidate.MaximumSequence < 0 ||
                candidate.LastEventSequence < 0)
            {
                throw new InvalidOperationException("The membership candidate set contains a negative Event aggregate.");
            }
        }
    }

    private static void AppendString(IncrementalHash hash, string value) =>
        AppendBytes(hash, Encoding.UTF8.GetBytes(value));

    private static void AppendBytes(IncrementalHash hash, ReadOnlySpan<byte> value)
    {
        AppendInt32(hash, value.Length);
        hash.AppendData(value);
    }

    private static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void AppendInt64(IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static bool TryDecodeSha256(string value, out byte[] bytes)
    {
        bytes = [];
        if (!IsSha256Hex(value)) return false;
        try
        {
            bytes = Convert.FromHexString(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
