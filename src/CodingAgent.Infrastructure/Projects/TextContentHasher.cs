using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.Infrastructure.Projects;

/// <summary>
/// Hashes losslessly decoded text, removing exactly one UTF-8/16/32 BOM when present.
/// Malformed Unicode must not acquire the identity of valid replacement-character text.
/// </summary>
internal static class TextContentHasher
{
    public const string InvalidUnicodeMessage = "Text content is not valid Unicode for its encoding.";

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(true, true);
    private static readonly Encoding StrictUtf16LittleEndian = new UnicodeEncoding(false, true, true);
    private static readonly Encoding StrictUtf16BigEndian = new UnicodeEncoding(true, true, true);
    private static readonly Encoding StrictUtf32LittleEndian = new UTF32Encoding(false, true, true);
    private static readonly Encoding StrictUtf32BigEndian = new UTF32Encoding(true, true, true);

    private const int ChunkCharacters = 1024;
    private const int ScratchBytes = 4096;

    public static string Compute(string content)
    {
        // Preserve Encoding.GetBytes(string)'s existing null parameter contract.
        ArgumentNullException.ThrowIfNull(content, "s");
        Span<byte> scratch = stackalloc byte[ScratchBytes];
        Span<byte> digest = stackalloc byte[32];
        try
        {
            if (content.Length <= ChunkCharacters)
            {
                var written = StrictUtf8.GetBytes(content.AsSpan(), scratch);
                SHA256.HashData(scratch[..written], digest);
            }
            else
            {
                var encoder = StrictUtf8.GetEncoder();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var remaining = content.AsSpan();
                while (!remaining.IsEmpty)
                {
                    var count = Math.Min(ChunkCharacters, remaining.Length);
                    AppendUtf8(hash, encoder, remaining[..count], scratch, count == remaining.Length);
                    remaining = remaining[count..];
                }
                hash.GetHashAndReset(digest);
            }
            return Convert.ToHexString(digest);
        }
        catch (EncoderFallbackException)
        {
            // Fallback exceptions can disclose source characters. Do not retain an inner exception.
            throw new InvalidDataException(InvalidUnicodeMessage);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scratch);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    public static string Compute(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var encoding = DetectEncoding(bytes, out var preambleLength);
        var content = bytes.AsSpan(preambleLength);
        Span<byte> digest = stackalloc byte[32];
        try
        {
            // Hash the decoder-produced characters, not a separate later read of mutable
            // source bytes. All encodings follow the same strict, fixed-buffer pipeline.
            HashTranscoded(encoding, content, digest);
            return Convert.ToHexString(digest);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EncoderFallbackException)
        {
            throw new InvalidDataException(InvalidUnicodeMessage);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    private static void HashTranscoded(Encoding encoding, ReadOnlySpan<byte> content, Span<byte> digest)
    {
        Span<char> characters = stackalloc char[ChunkCharacters];
        Span<byte> scratch = stackalloc byte[ScratchBytes];
        try
        {
            var decoder = encoding.GetDecoder();
            var encoder = StrictUtf8.GetEncoder();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var remaining = content;
            while (true)
            {
                // Present the remaining source with final flush enabled. Convert consumes only
                // what fits in the fixed character span and retains incomplete decoder state.
                decoder.Convert(remaining, characters, flush: true,
                    out var bytesUsed, out var charsUsed, out var completed);
                if ((!completed && bytesUsed == 0 && charsUsed == 0) ||
                    (completed && bytesUsed != remaining.Length))
                    throw new InvalidOperationException("Text hash decoder did not consume the complete input.");
                remaining = remaining[bytesUsed..];
                AppendUtf8(hash, encoder, characters[..charsUsed], scratch, completed);
                if (completed) break;
            }
            // Both strict decoder and encoder have successfully flushed before returning a digest.
            hash.GetHashAndReset(digest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(characters));
            CryptographicOperations.ZeroMemory(scratch);
        }
    }

    private static void AppendUtf8(
        IncrementalHash hash, Encoder encoder, ReadOnlySpan<char> characters, Span<byte> scratch, bool flush)
    {
        // The buffer fits1024 UTF16 code units plus a carried high surrogate. Keep per-call
        // encoder state across chunks, including a pair split at a character-buffer boundary.
        encoder.Convert(characters, scratch, flush, out var charsUsed, out var bytesUsed, out var completed);
        if (charsUsed != characters.Length || (flush && !completed))
            throw new InvalidOperationException("Text hash encoder did not consume the complete chunk.");
        hash.AppendData(scratch[..bytesUsed]);
    }

    public static bool TryCompute(byte[] bytes, out string? hash)
    {
        try
        {
            hash = Compute(bytes);
            return true;
        }
        catch (InvalidDataException)
        {
            hash = null;
            return false;
        }
    }

    public static string Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var encoding = DetectEncoding(bytes, out var preambleLength);
        return DecodeStrict(encoding, bytes.AsSpan(preambleLength));
    }

    // Same BOM and strict fallback policy as Decode, without allocating the decoded string.
    public static int CountCharacters(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var encoding = DetectEncoding(bytes, out var preambleLength);
        try
        {
            return encoding.GetCharCount(bytes.AsSpan(preambleLength));
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException(InvalidUnicodeMessage);
        }
    }

    private static Encoding DetectEncoding(ReadOnlySpan<byte> content, out int preambleLength)
    {
        Encoding encoding;
        // UTF-32 LE shares its first two bytes with UTF-16 LE; inspect the longer BOM first.
        if (content.StartsWith(StrictUtf32LittleEndian.Preamble))
            encoding = StrictUtf32LittleEndian;
        else if (content.StartsWith(StrictUtf32BigEndian.Preamble))
            encoding = StrictUtf32BigEndian;
        else if (content.StartsWith(StrictUtf8.Preamble))
            encoding = StrictUtf8;
        else if (content.StartsWith(StrictUtf16LittleEndian.Preamble))
            encoding = StrictUtf16LittleEndian;
        else if (content.StartsWith(StrictUtf16BigEndian.Preamble))
            encoding = StrictUtf16BigEndian;
        else
        {
            preambleLength = 0;
            return StrictUtf8;
        }
        preambleLength = encoding.Preamble.Length;
        return encoding;
    }

    private static string DecodeStrict(Encoding encoding, ReadOnlySpan<byte> content)
    {
        try
        {
            return encoding.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException(InvalidUnicodeMessage);
        }
    }
}
