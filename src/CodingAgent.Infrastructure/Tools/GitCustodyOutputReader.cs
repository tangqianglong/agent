using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CodingAgent.Application.Utilities;

namespace CodingAgent.Infrastructure.Tools;

internal static class GitCustodyOutputReader
{
    internal const int MaximumReadCharacters = 1024 * 1024;

    internal static Task<string> ReadAsync(StreamReader reader) => ReadAsync(reader, ArrayPool<char>.Shared);

    internal static async Task<string> ReadAsync(StreamReader reader, ArrayPool<char> pool)
    {
        var buffer = new BoundedTextBuffer(8192);
        var chunk = pool.Rent(1024);
        var totalCharacters = 0;
        try
        {
            while (true)
            {
                // One extra decoded character distinguishes exact-limit EOF from overflow.
                // Never expand a read to the physical size of an oversized rental near the limit.
                var readLength = Math.Min(chunk.Length, MaximumReadCharacters - totalCharacters + 1);
                var read = await reader.ReadAsync(chunk.AsMemory(0, readLength));
                if (read == 0)
                    break;
                totalCharacters += read;
                if (totalCharacters > MaximumReadCharacters)
                    throw new IOException("Git custody output exceeded the hard transfer limit.");
                buffer.Append(chunk.AsSpan(0, read));
            }
            return buffer.ToString();
        }
        finally
        {
            // Diagnostics can contain credentials. Erase while still owning the full rental;
            // a pool may discard it, and Return may fail after ownership has changed.
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chunk.AsSpan()));
            pool.Return(chunk);
        }
    }
}
