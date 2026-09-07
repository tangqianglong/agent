using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Application.Utilities;

/// <summary>
/// SHA256 of the unmodified, BOM-free Encoding.UTF8 bytes, including its replacement fallback.
/// Uses bounded scratch space; it does not normalize text or impose a payload admission limit.
/// </summary>
public static class Utf8ContentHash
{
    private const int ChunkCharacters = 1024;
    // Default UTF8 needs at most 3 * (ChunkCharacters + 1) bytes, including a carried surrogate.
    private const int ScratchBytes = 4096;

    public static string ComputeSha256(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Span<byte> scratch = stackalloc byte[ScratchBytes];
        Span<byte> digest = stackalloc byte[32];
        try
        {
            if (value.Length <= ChunkCharacters)
            {
                var written = Encoding.UTF8.GetBytes(value.AsSpan(), scratch);
                SHA256.HashData(scratch[..written], digest);
            }
            else
            {
                // Per-call state preserves surrogate pairs across chunks, without cross-call state.
                var encoder = Encoding.UTF8.GetEncoder();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var remaining = value.AsSpan();
                while (!remaining.IsEmpty)
                {
                    var count = Math.Min(ChunkCharacters, remaining.Length);
                    var flush = count == remaining.Length;
                    encoder.Convert(remaining[..count], scratch, flush,
                        out var charsUsed, out var bytesUsed, out var completed);
                    // The buffer fits even worst-case fallback. Never return a partial digest.
                    if (charsUsed != count || (flush && !completed))
                        throw new InvalidOperationException("UTF8 hash encoder did not consume the complete chunk.");
                    hash.AppendData(scratch[..bytesUsed]);
                    remaining = remaining[count..];
                }
                hash.GetHashAndReset(digest);
            }
            return Convert.ToHexString(digest).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scratch);
            CryptographicOperations.ZeroMemory(digest);
        }
    }
}
