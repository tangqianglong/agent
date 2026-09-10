using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodingAgent.Api;

// Own both SQL decoder scratch rentals until cleanup, including partial acquisition.
internal sealed class SqlPayloadReadBufferLease : IDisposable
{
    private readonly ArrayPool<char> _characterPool;
    private readonly ArrayPool<byte> _bytePool;
    private int _disposed;

    internal char[] Characters { get; }
    internal byte[] Bytes { get; }

    internal SqlPayloadReadBufferLease(
        ArrayPool<char> characterPool, ArrayPool<byte> bytePool,
        int minimumCharacterLength, int minimumByteLength)
    {
        ArgumentNullException.ThrowIfNull(characterPool);
        ArgumentNullException.ThrowIfNull(bytePool);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumCharacterLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumByteLength);
        _characterPool = characterPool;
        _bytePool = bytePool;
        Characters = characterPool.Rent(minimumCharacterLength);
        try
        {
            Bytes = bytePool.Rent(minimumByteLength);
        }
        catch
        {
            try
            {
                ReturnCharacters();
            }
            catch
            {
                // Rollback must not replace the original allocation failure.
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var characterCleanupSucceeded = false;
        try
        {
            ReturnCharacters();
            characterCleanupSucceeded = true;
        }
        finally
        {
            try
            {
                CryptographicOperations.ZeroMemory(Bytes.AsSpan());
                _bytePool.Return(Bytes, clearArray: true);
            }
            catch when (!characterCleanupSucceeded)
            {
                // Attempt both returns, but preserve the original character cleanup failure.
            }
        }
    }

    private void ReturnCharacters()
    {
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(Characters.AsSpan()));
        _characterPool.Return(Characters, clearArray: true);
    }
}
