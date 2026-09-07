using System.Security.Cryptography;
using System.Text;

namespace CodingAgent.UnitTests;

/// <summary>
/// Hashes losslessly decoded text, removing exactly one UTF-8/16/32 BOM when present.
/// Malformed Unicode must not acquire the identity of valid replacement-character text.
/// </summary>
internal static class Round455TextHashOracle
{
    public const string InvalidUnicodeMessage = "Text content is not valid Unicode for its encoding.";

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(true, true);
    private static readonly Encoding StrictUtf16LittleEndian = new UnicodeEncoding(false, true, true);
    private static readonly Encoding StrictUtf16BigEndian = new UnicodeEncoding(true, true, true);
    private static readonly Encoding StrictUtf32LittleEndian = new UTF32Encoding(false, true, true);
    private static readonly Encoding StrictUtf32BigEndian = new UTF32Encoding(true, true, true);

    public static string Compute(string content)
    {
        try
        {
            return Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(content)));
        }
        catch (EncoderFallbackException)
        {
            // Fallback exceptions can disclose source characters. Do not retain an inner exception.
            throw new InvalidDataException(InvalidUnicodeMessage);
        }
    }

    public static string Compute(byte[] bytes) => Compute(Decode(bytes));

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
