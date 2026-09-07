using System.Buffers;
using System.Security.Cryptography;

namespace CodingAgent.Api.Middleware;

// Covers both our pre-read scratch and FileBufferingReadStream memory/spill rentals.
internal sealed class RequestBodyBufferPool(ArrayPool<byte> inner) : ArrayPool<byte>
{
    public override byte[] Rent(int minimumLength) => inner.Rent(minimumLength);

    public override void Return(byte[] array, bool clearArray = false)
    {
        ArgumentNullException.ThrowIfNull(array);
        // Clear while we still own the entire rental, including unused capacity. Do not
        // rely on clearArray: a pool may discard the array without clearing its contents.
        CryptographicOperations.ZeroMemory(array);
        inner.Return(array, clearArray: false);
    }
}
