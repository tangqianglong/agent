using System.Text;

namespace CodingAgent.Api.Security;

/// <summary>Reject lossy replacement at credential and idempotency hash boundaries.</summary>
internal static class IdentityTextEncoding
{
    // Never expose the encoder or change its fallback. Valid Unicode keeps its existing bytes;
    // malformed UTF-16 must not alias the literal replacement character during hashing.
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public static bool TryGetUtf8ByteCount(string value, out int byteCount)
    {
        try
        {
            byteCount = StrictUtf8.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            byteCount = 0;
            return false;
        }
    }
}
